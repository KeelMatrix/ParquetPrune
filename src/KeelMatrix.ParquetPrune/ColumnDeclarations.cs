using System.Buffers.Binary;
using System.Numerics;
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
        if (declared == 0 || (!canEncodeValues && column.NumValues > 0)) throw ParquetPruneException.Invalid();
        const int dictionaryValues = (1 << (int)Encoding.Plain) | (1 << (int)Encoding.PlainDictionary);
        if (column.DictionaryPageOffset.HasValue && (declared & dictionaryValues) == 0) throw ParquetPruneException.Invalid();
        if (column.EncodingStats is not { } pages) return;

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
                // Compact Protocol tags, required scalars and struct stops, excluding all page payload.
                int headerBytes = page.PageType == PageType.DataPage ? 17 : 21;
                dataHeaderBytes = checked(dataHeaderBytes + (long)page.Count * headerBytes);
                hasV1Pages |= page.PageType == PageType.DataPage && page.Count > 0;
            }
            if (page.Count > 0) used |= bit;
        }
        if (dictionaryPages != (column.DictionaryPageOffset.HasValue ? 1 : 0)
            || (column.NumValues > 0 && dataHeaderBytes == 0)
            || (column.DataPageOffset == 0 && dataHeaderBytes > 0))
            throw ParquetPruneException.Invalid();
        long dictionaryHeaderBytes = 13 * dictionaryPages;
        long headerBytesRequired = checked(dictionaryHeaderBytes + dataHeaderBytes);
        if (headerBytesRequired > column.TotalCompressedSize || headerBytesRequired > column.TotalUncompressedSize)
            throw ParquetPruneException.Invalid();
        if (column.DataPageOffset != 0 && (dataHeaderBytes > end - column.DataPageOffset ||
            (column.DictionaryPageOffset is long start && dictionaryHeaderBytes > column.DataPageOffset - start)))
            throw ParquetPruneException.Invalid();

        // Chunk lists also include level encodings and writers may list dictionary indices for an empty group.
        int levels = 1 << (int)Encoding.Rle;
        if (hasV1Pages) levels |= 1 << (int)Encoding.BitPacked;
        if (column.NumValues > 0 && (declared & ~(used | levels)) != 0) throw ParquetPruneException.Invalid();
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

    internal static void ValidateStatistics(Statistics stats, SchemaElement field, LogicalType? annotation, long rows, bool typeOrder)
    {
        if (stats.NullCount is < 0 || stats.NullCount > rows ||
            (field.RepetitionType == FieldRepetitionType.Required && stats.NullCount > 0))
            throw ParquetPruneException.Invalid();
        long maxValues = rows - stats.NullCount.GetValueOrDefault();
        if (stats.DistinctCount is < 0 || stats.DistinctCount > maxValues ||
            (field.Type == PhysicalType.Boolean && stats.DistinctCount > 2) ||
            (stats.DistinctCount == 0 && maxValues > 0 && (stats.NullCount.HasValue || field.RepetitionType == FieldRepetitionType.Required)) ||
            stats.NanCount is < 0 || stats.NanCount > maxValues ||
            (stats.NanCount.HasValue && field.Type is not (PhysicalType.Float or PhysicalType.Double)))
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
        CheckBound(stats.Min);
        CheckBound(stats.Max);
        CheckBound(stats.MinValue);
        CheckBound(stats.MaxValue);
        if (stats.IsMinValueExact == true && stats.MinValue is null || stats.IsMaxValueExact == true && stats.MaxValue is null)
            throw ParquetPruneException.Invalid();
        if (annotation is LogicalType.IntType integer)
        {
            ValidateIntegerStatistics(stats, integer, typeOrder, maxValues);
            return;
        }

        if (stats.Min is { } min && stats.Max is { } max && Compare(min, max, field.Type, annotation, false) > 0)
            throw ParquetPruneException.Invalid();
        if (typeOrder && stats.MinValue is { } lower && stats.MaxValue is { } upper)
        {
            int? order = Compare(lower, upper, field.Type, annotation, true);
            if (order > 0) throw ParquetPruneException.Invalid();
            if (order == 0 && stats.DistinctCount > 1 &&
                field.Type is PhysicalType.Boolean or PhysicalType.ByteArray or PhysicalType.FixedLenByteArray &&
                annotation is not LogicalType.DecimalType)
                throw ParquetPruneException.Invalid();
            if (order < 0 && stats.IsMinValueExact == true && stats.IsMaxValueExact == true &&
                (maxValues - stats.NanCount.GetValueOrDefault() < 2 || stats.DistinctCount < (stats.NanCount > 0 ? 3 : 2)))
                throw ParquetPruneException.Invalid();
        }

        void CheckBound(byte[]? value)
        {
            if (value is null) return;
            if (stats.NanCount > 0 && stats.DistinctCount == 1) throw ParquetPruneException.Invalid();
            if ((width.HasValue && width != value.Length) || maxValues == 0 || stats.DistinctCount == 0 ||
                (stats.NanCount.HasValue && (stats.NanCount == maxValues ||
                (field.Type == PhysicalType.Float && float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(value))) ||
                (field.Type == PhysicalType.Double && double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(value))))))
                throw ParquetPruneException.Invalid();
        }
    }

    private static void ValidateIntegerStatistics(Statistics stats, LogicalType.IntType integer, bool typeOrder, long slots)
    {
        // Widen before arithmetic: a UINT64 interval can contain 2^64 different values.
        Int128 domainSize = Int128.One << integer.BitWidth;
        Int128 first = integer.IsSigned ? -(domainSize / 2) : 0;
        Int128 last = first + domainSize - 1;
        Int128? oldMin = Decode(stats.Min), oldMax = Decode(stats.Max);
        Int128? lower = Decode(stats.MinValue), upper = Decode(stats.MaxValue);
        Int128 low = typeOrder ? lower ?? first : first;
        Int128 high = typeOrder ? upper ?? last : last;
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
            case PhysicalType.ByteArray or PhysicalType.FixedLenByteArray when typeOrder:
                if (annotation is LogicalType.DecimalType)
                    return new BigInteger(min, isBigEndian: true).CompareTo(new BigInteger(max, isBigEndian: true));
                return min.SequenceCompareTo(max);
            default:
                return null;
        }
    }

    private static int? CompareFloating(double min, double max) =>
        double.IsNaN(min) || double.IsNaN(max) ? null : min.CompareTo(max);
}
