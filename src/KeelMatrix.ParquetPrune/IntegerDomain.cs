using System.Buffers.Binary;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

// Keep the full logical domain for decoding bounds. A narrower storage limit
// applies to observations and to the intersection of the usable ranges.
internal sealed class IntegerDomain
{
    private readonly int bitWidth;
    private readonly bool signed;
    private readonly int? maxBits;
    private readonly Int128 domainSize, first, last;

    internal IntegerDomain(SchemaElement field, LogicalType? annotation)
    {
        var integer = annotation as LogicalType.IntType;
        bitWidth = integer?.BitWidth ?? (field.Type == PhysicalType.Int32 ? 32 : 64);
        signed = integer?.IsSigned ?? true;
        maxBits = field.TypeLength;
        // Widen before arithmetic. A UINT64 interval can contain 2^64 values.
        domainSize = Int128.One << bitWidth;
        first = signed ? -(domainSize / 2) : 0;
        last = first + domainSize - 1;
        if (annotation is LogicalType.TimeType time)
        {
            first = 0;
            last = time.Unit switch
            {
                TimeUnit.Millis => 86_400_000L,
                TimeUnit.Micros => 86_400_000_000L,
                TimeUnit.Nanos => 86_400_000_000_000L,
                _ => throw new NotSupportedException()
            } - 1;
        }
        else if (annotation is LogicalType.DecimalType number)
        {
            // Schema validation limits integer-backed precision to 9 or 18.
            Int128 power = 1;
            for (int i = 0; i < number.Precision; i++) power *= 10;
            last = power - 1;
            first = -last;
        }
    }

    internal void Validate(Statistics stats, bool typeOrder, long slots)
    {
        Int128? oldMin = Decode(stats.Min), oldMax = Decode(stats.Max);
        Int128? lower = Decode(stats.MinValue), upper = Decode(stats.MaxValue);
        Int128 low = typeOrder ? lower ?? first : first;
        Int128 high = typeOrder ? upper ?? last : last;
        if (maxBits is int bits)
        {
            // A loose bound can extend beyond the values that fit in the file.
            // Intersect the ranges without treating a clipped bound as an observation.
            Int128 size = Int128.One << bits;
            Int128 min = signed ? -(size / 2) : 0;
            Int128 max = min + size - 1;
            if ((stats.IsMinValueExact == true && (lower < min || lower > max)) ||
                (stats.IsMaxValueExact == true && (upper < min || upper > max)))
                throw ParquetPruneException.Invalid();
            low = Int128.Max(low, min);
            high = Int128.Min(high, max);
        }
        if (low > high || oldMin < low || oldMin > high || oldMax < low || oldMax > high)
            throw ParquetPruneException.Invalid();

        // Deprecated extrema always use signed physical order. For full-width unsigned columns
        // the high-bit half precedes the low-bit half in that order.
        bool wraps = !signed && bitWidth >= 32;
        Int128 SignedOrder(Int128 value) => wraps && value >= domainSize / 2 ? value - domainSize : value;
        Int128 legacyLow = oldMin.HasValue ? SignedOrder(oldMin.Value) : wraps ? -domainSize / 2 : first;
        Int128 legacyHigh = oldMax.HasValue ? SignedOrder(oldMax.Value) : wraps ? domainSize / 2 - 1 : last;
        if (legacyLow > legacyHigh) throw ParquetPruneException.Invalid();
        Int128 Overlap(Int128 a, Int128 b) => Int128.Max(0, Int128.Min(high, b) - Int128.Max(low, a) + 1);
        Int128 capacity = Overlap(legacyLow, legacyHigh);
        if (wraps && legacyLow < 0)
            capacity += Overlap(legacyLow + domainSize, Int128.Min(legacyHigh, -1) + domainSize);
        if (stats.DistinctCount > capacity) throw ParquetPruneException.Invalid();

        Span<Int128> observed = stackalloc Int128[4];
        int count = 0;
        if (oldMin.HasValue) observed[count++] = oldMin.Value;
        if (oldMax.HasValue) observed[count++] = oldMax.Value;
        if (typeOrder && stats.IsMinValueExact == true) observed[count++] = lower!.Value;
        if (typeOrder && stats.IsMaxValueExact == true) observed[count++] = upper!.Value;
        int distinct = 0;
        for (int i = 0; i < count; i++)
        {
            Int128 value = observed[i];
            if (SignedOrder(value) < legacyLow || SignedOrder(value) > legacyHigh)
                throw ParquetPruneException.Invalid();
            if (!observed[..i].Contains(value)) distinct++;
        }
        if (distinct > slots || stats.DistinctCount < distinct) throw ParquetPruneException.Invalid();

        Int128? Decode(byte[]? bytes)
        {
            if (bytes == null) return null;
            Int128 value = bytes.Length == 8
                ? (signed ? (Int128)BinaryPrimitives.ReadInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes))
                : (signed ? (Int128)BinaryPrimitives.ReadInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            if (value < first || value > last) throw ParquetPruneException.Invalid();
            return value;
        }
    }
}
