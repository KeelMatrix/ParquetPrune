using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Unicode;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal static class ColumnDeclarations
{
    internal static void ValidateEncodings(ColumnMetaData column, long end)
    {
        int declared = 0;
        bool canEncodeValues = false;
        foreach (var encoding in column.Encodings)
        {
            if ((int)encoding is < 0 or > 9 or 1) throw new NotSupportedException();
            bool values = SupportsValues(encoding, column.Type);
            if (!values && encoding is not (Encoding.Rle or Encoding.BitPacked)) throw ParquetPruneException.Invalid();
            if (encoding is Encoding.PlainDictionary or Encoding.RleDictionary && column.DictionaryPageOffset is null)
                throw ParquetPruneException.Invalid();
            declared |= 1 << (int)encoding;
            canEncodeValues |= values;
        }
        if ((declared == 0 && column.TotalCompressedSize != 0) || (!canEncodeValues && column.NumValues > 0))
            throw ParquetPruneException.Invalid();
        const int dictionaryValues = (1 << (int)Encoding.Plain) | (1 << (int)Encoding.PlainDictionary);
        if (column.DictionaryPageOffset.HasValue && (declared & dictionaryValues) == 0) throw ParquetPruneException.Invalid();
        bool requiresData = column.NumValues > 0 || column.DataPageOffset != 0;
        long dataBytes = requiresData ? DataHeaderV1 : 0;
        if (column.EncodingStats is { } pages)
            dataBytes = CountDataHeaderBytes(column, pages, declared, requiresData);

        long dictionaryBytes = column.DictionaryPageOffset.HasValue ? 13 : 0;
        long minimum = checked(dictionaryBytes + dataBytes);
        if (minimum > column.TotalUncompressedSize || minimum > column.TotalCompressedSize)
            throw ParquetPruneException.Invalid();
        if (requiresData && (dataBytes > end - column.DataPageOffset ||
            (column.DictionaryPageOffset is long start && dictionaryBytes > column.DataPageOffset - start)))
            throw ParquetPruneException.Invalid();
    }

    // Required Compact Protocol tags, scalar fields and struct stops, excluding payload.
    private const int DataHeaderV1 = 17;
    private const int DataHeaderV2 = 21;

    private static long CountDataHeaderBytes(ColumnMetaData column, IReadOnlyList<PageEncodingStats> pages, int declared, bool requiresData)
    {
        int used = 0;
        long dictionaryPages = 0, dataHeaderBytes = 0;
        bool hasV1Pages = false;
        foreach (var page in pages)
        {
            int bit = 1 << (int)page.Encoding;
            if ((declared & bit) == 0) throw ParquetPruneException.Invalid();
            if (page.PageType == PageType.DictionaryPage)
            {
                if (page.Encoding is not (Encoding.Plain or Encoding.PlainDictionary)) throw ParquetPruneException.Invalid();
                dictionaryPages = checked(dictionaryPages + page.Count);
            }
            else
            {
                if (!SupportsValues(page.Encoding, column.Type)) throw ParquetPruneException.Invalid();
                int headerBytes = page.PageType == PageType.DataPage ? DataHeaderV1 : DataHeaderV2;
                dataHeaderBytes = checked(dataHeaderBytes + (long)page.Count * headerBytes);
                hasV1Pages |= page.PageType == PageType.DataPage && page.Count > 0;
            }
            if (page.Count > 0) used |= bit;
        }
        if (dictionaryPages != (column.DictionaryPageOffset.HasValue ? 1 : 0)
            || requiresData != (dataHeaderBytes > 0))
            throw ParquetPruneException.Invalid();

        // Chunk lists also include level encodings and writers may list dictionary indices for an empty group.
        int levels = 1 << (int)Encoding.Rle;
        if (hasV1Pages) levels |= 1 << (int)Encoding.BitPacked;
        if (column.NumValues > 0 && (declared & ~(used | levels)) != 0) throw ParquetPruneException.Invalid();
        return dataHeaderBytes;
    }

    private static bool SupportsValues(Encoding encoding, PhysicalType type) => encoding switch
    {
        Encoding.Plain or Encoding.PlainDictionary or Encoding.RleDictionary => true,
        Encoding.Rle => type == PhysicalType.Boolean,
        Encoding.DeltaBinaryPacked => type is PhysicalType.Int32 or PhysicalType.Int64,
        Encoding.DeltaLengthByteArray => type == PhysicalType.ByteArray,
        Encoding.DeltaByteArray => type is PhysicalType.ByteArray or PhysicalType.FixedLenByteArray,
        Encoding.ByteStreamSplit => type is PhysicalType.Int32 or PhysicalType.Int64 or PhysicalType.Float or
            PhysicalType.Double or PhysicalType.FixedLenByteArray,
        _ => false
    };

    internal static void ValidateStatistics(Statistics stats, SchemaElement field, LogicalType? annotation, long rows, bool typeOrder,
        CancellationToken token)
    {
        if (stats.NullCount is < 0 || stats.NullCount > rows ||
            (field.RepetitionType == FieldRepetitionType.Required && stats.NullCount > 0))
            throw ParquetPruneException.Invalid();
        long maxValues = rows - stats.NullCount.GetValueOrDefault();
        if (stats.DistinctCount is < 0 || stats.DistinctCount > maxValues ||
            (field.Type == PhysicalType.Boolean && stats.DistinctCount > 2) ||
            (stats.DistinctCount == 0 && maxValues > 0 && (stats.NullCount.HasValue || field.RepetitionType == FieldRepetitionType.Required)) ||
            stats.NanCount is < 0 || stats.NanCount > maxValues ||
            (stats.NanCount.HasValue && field.Type is not (PhysicalType.Float or PhysicalType.Double)) ||
            (stats.NanCount > 0 && stats.DistinctCount == 0))
            throw ParquetPruneException.Invalid();

        int? width = field.Type switch
        {
            PhysicalType.Boolean => 1,
            PhysicalType.Int32 or PhysicalType.Float => 4,
            PhysicalType.Int64 or PhysicalType.Double => 8,
            PhysicalType.Int96 => 12,
            PhysicalType.FixedLenByteArray => field.TypeLength,
            _ => null
        };
        BigInteger? decimalLimit = null;
        CheckBound(stats.Min);
        CheckBound(stats.Max);
        CheckBound(stats.MinValue);
        CheckBound(stats.MaxValue);
        if (stats.IsMinValueExact == true && stats.MinValue is null || stats.IsMaxValueExact == true && stats.MaxValue is null)
            throw ParquetPruneException.Invalid();
        if (annotation is LogicalType.IntType integer)
        {
            ValidateIntegerStatistics(stats, integer, field.TypeLength, typeOrder, maxValues);
            return;
        }

        if (field.Type == PhysicalType.ByteArray && field.TypeLength is int bits)
        {
            int bytes = bits / 8;
            if (stats.Min?.Length > bytes || stats.Max?.Length > bytes ||
                (stats.IsMinValueExact == true && stats.MinValue?.Length > bytes) ||
                (stats.IsMaxValueExact == true && stats.MaxValue?.Length > bytes))
                throw ParquetPruneException.Invalid();
        }

        if (field.Type != PhysicalType.Int96)
            ValidateScalarBounds(stats, field.Type!.Value, annotation, typeOrder, maxValues);

        void CheckBound(byte[]? value)
        {
            if (value is null) return;
            token.ThrowIfCancellationRequested();
            if (stats.NanCount > 0 && stats.DistinctCount == 1) throw ParquetPruneException.Invalid();
            if ((width.HasValue && width != value.Length) || maxValues == 0 || stats.DistinctCount == 0 ||
                (stats.NanCount.HasValue && (stats.NanCount == maxValues ||
                (field.Type == PhysicalType.Float && float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(value))) ||
                (field.Type == PhysicalType.Double && double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(value))))))
                throw ParquetPruneException.Invalid();
            switch (annotation)
            {
                case LogicalType.StringType:
                    ValidateText(value, token);
                    break;
                case LogicalType.DecimalType number:
                    ValidateCoefficient(value, field.Type!.Value, number.Precision, ref decimalLimit);
                    break;
                case LogicalType.TimeType time:
                    long ticks = value.Length == 4 ? BinaryPrimitives.ReadInt32LittleEndian(value) : BinaryPrimitives.ReadInt64LittleEndian(value);
                    long day = time.Unit switch
                    {
                        TimeUnit.Millis => 86_400_000L,
                        TimeUnit.Micros => 86_400_000_000L,
                        TimeUnit.Nanos => 86_400_000_000_000L,
                        _ => throw new NotSupportedException()
                    };
                    if (ticks < 0 || ticks >= day) throw ParquetPruneException.Invalid();
                    break;
            }
        }
    }

    private static void ValidateText(ReadOnlySpan<byte> value, CancellationToken token)
    {
        const int block = 64 * 1024;
        while (value.Length > block)
        {
            token.ThrowIfCancellationRequested();
            int end = block;
            // A valid scalar can cross this boundary with at most three continuation bytes.
            while (end > block - 3 && (value[end] & 0xc0) == 0x80) end--;
            if (!Utf8.IsValid(value[..end])) throw ParquetPruneException.Invalid();
            value = value[end..];
        }
        if (!Utf8.IsValid(value)) throw ParquetPruneException.Invalid();
    }

    private static void ValidateCoefficient(ReadOnlySpan<byte> bytes, PhysicalType type, int precision, ref BigInteger? limit)
    {
        if (bytes.IsEmpty) throw ParquetPruneException.Invalid();
        // Even 2^(8n) is smaller than 10^(3n). A huge declared precision costs nothing here.
        if (precision >= 3 * bytes.Length) return;
        BigInteger coefficient = type switch
        {
            PhysicalType.Int32 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
            PhysicalType.Int64 => BinaryPrimitives.ReadInt64LittleEndian(bytes),
            _ => new BigInteger(bytes, isBigEndian: true)
        };
        var magnitude = BigInteger.Abs(coefficient);
        long bits = magnitude.GetBitLength();
        // 3.321928 < log2(10) < 3.321929. Only overlapping bit lengths need an exact power.
        if (bits * 1_000_000 <= precision * 3_321_928L) return;
        if ((bits - 1) * 1_000_000 >= precision * 3_321_929L) throw ParquetPruneException.Invalid();
        limit ??= BigInteger.Pow(10, precision);
        if (magnitude >= limit.Value) throw ParquetPruneException.Invalid();
    }

    private static void ValidateScalarBounds(Statistics stats, PhysicalType type, LogicalType? annotation, bool typeOrder, long slots)
    {
        var lower = typeOrder ? stats.MinValue : null;
        var upper = typeOrder ? stats.MaxValue : null;
        int? Order(byte[]? a, byte[]? b, bool modern) =>
            a == null || b == null ? null : Compare(a, b, type, annotation, modern);

        if (Order(stats.Min, stats.Max, false) > 0 || Order(lower, upper, true) > 0)
            throw ParquetPruneException.Invalid();

        // Legacy extrema occurred in the chunk. Only explicitly exact modern endpoints
        // add observations, but even an inexact ordered bound constrains every observation.
        ReadOnlySpan<byte[]?> observations = [stats.Min, stats.Max,
            stats.IsMinValueExact == true ? lower : null, stats.IsMaxValueExact == true ? upper : null];
        int distinct = 0;
        for (int i = 0; i < observations.Length; i++)
        {
            var value = observations[i];
            if (value == null || IsNaN(value, type)) continue;
            if (Order(value, stats.Min, false) < 0 || Order(value, stats.Max, false) > 0 ||
                Order(value, lower, true) < 0 || Order(value, upper, true) > 0)
                throw ParquetPruneException.Invalid();
            bool seen = false;
            foreach (var previous in observations[..i])
                if (Order(value, previous, true) == 0) { seen = true; break; }
            if (!seen) distinct++;
        }
        long nans = stats.NanCount.GetValueOrDefault();
        if (distinct > slots - nans || stats.DistinctCount < distinct + (nans > 0 ? 1 : 0))
            throw ParquetPruneException.Invalid();

        if (stats.DistinctCount is not > 1) return;
        bool floating = type is PhysicalType.Float or PhysicalType.Double;
        if (floating && !stats.NanCount.HasValue) return;
        bool commonOrder = type is not (PhysicalType.ByteArray or PhysicalType.FixedLenByteArray) || annotation is LogicalType.DecimalType;
        byte[]? singleton = null;
        if (Order(stats.Min, stats.Max, false) == 0) singleton = stats.Min;
        else if (Order(lower, upper, true) == 0) singleton = lower;
        else if (commonOrder && Order(stats.Min, upper, true) == 0) singleton = upper;
        else if (commonOrder && Order(lower, stats.Max, true) == 0) singleton = lower;
        else if (type == PhysicalType.Boolean)
        {
            if (Order(stats.Min, [1], false) == 0 || Order(lower, [1], true) == 0) singleton = [1];
            else if (Order(stats.Max, [0], false) == 0 || Order(upper, [0], true) == 0) singleton = [0];
        }
        if (singleton == null) return;
        // TYPE_ORDER does not distinguish the two signs of zero. Each NaN slot
        // can supply at most one additional distinct value.
        int ordinaryCapacity = floating && FloatingValue(singleton, type) == 0 ? 2 : 1;
        if (stats.DistinctCount - nans > ordinaryCapacity) throw ParquetPruneException.Invalid();
    }

    private static void ValidateIntegerStatistics(Statistics stats, LogicalType.IntType integer, int? maxBits, bool typeOrder, long slots)
    {
        // Widen before arithmetic: a UINT64 interval can contain 2^64 different values.
        Int128 domainSize = Int128.One << integer.BitWidth;
        Int128 first = integer.IsSigned ? -(domainSize / 2) : 0;
        Int128 last = first + domainSize - 1;
        Int128? oldMin = Decode(stats.Min), oldMax = Decode(stats.Max);
        Int128? lower = Decode(stats.MinValue), upper = Decode(stats.MaxValue);
        Int128 low = typeOrder ? lower ?? first : first;
        Int128 high = typeOrder ? upper ?? last : last;
        if (maxBits is int bits)
        {
            // A loose bound can extend beyond the values that fit in the file.
            // Intersect the ranges without treating a clipped bound as an observation.
            Int128 size = Int128.One << bits;
            Int128 min = integer.IsSigned ? -(size / 2) : 0;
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
        bool wraps = !integer.IsSigned && integer.BitWidth >= 32;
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
        if (typeOrder && stats.IsMinValueExact == true) observed[count++] = low;
        if (typeOrder && stats.IsMaxValueExact == true) observed[count++] = high;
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
                ? (integer.IsSigned ? (Int128)BinaryPrimitives.ReadInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes))
                : (integer.IsSigned ? (Int128)BinaryPrimitives.ReadInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            if (value < first || value > last) throw ParquetPruneException.Invalid();
            return value;
        }
    }

    private static int? Compare(ReadOnlySpan<byte> min, ReadOnlySpan<byte> max, PhysicalType? type, LogicalType? annotation, bool typeOrder)
    {
        switch (type)
        {
            case PhysicalType.Boolean:
                return (min[0] & 1).CompareTo(max[0] & 1);
            case PhysicalType.Int32:
                return BinaryPrimitives.ReadInt32LittleEndian(min).CompareTo(BinaryPrimitives.ReadInt32LittleEndian(max));
            case PhysicalType.Int64:
                return BinaryPrimitives.ReadInt64LittleEndian(min).CompareTo(BinaryPrimitives.ReadInt64LittleEndian(max));
            case PhysicalType.Float:
                return CompareFloating(BinaryPrimitives.ReadSingleLittleEndian(min), BinaryPrimitives.ReadSingleLittleEndian(max));
            case PhysicalType.Double:
                return CompareFloating(BinaryPrimitives.ReadDoubleLittleEndian(min), BinaryPrimitives.ReadDoubleLittleEndian(max));
            case PhysicalType.ByteArray or PhysicalType.FixedLenByteArray:
                if (annotation is LogicalType.DecimalType)
                    return new BigInteger(min, isBigEndian: true).CompareTo(new BigInteger(max, isBigEndian: true));
                return typeOrder ? min.SequenceCompareTo(max)
                    : MemoryMarshal.Cast<byte, sbyte>(min).SequenceCompareTo(MemoryMarshal.Cast<byte, sbyte>(max));
            default:
                return null;
        }
    }

    private static double FloatingValue(ReadOnlySpan<byte> value, PhysicalType type) => type == PhysicalType.Float
        ? BinaryPrimitives.ReadSingleLittleEndian(value) : BinaryPrimitives.ReadDoubleLittleEndian(value);

    private static bool IsNaN(ReadOnlySpan<byte> value, PhysicalType type) =>
        type is PhysicalType.Float or PhysicalType.Double && double.IsNaN(FloatingValue(value, type));

    private static int? CompareFloating(double min, double max) =>
        double.IsNaN(min) || double.IsNaN(max) ? null : min.CompareTo(max);
}
