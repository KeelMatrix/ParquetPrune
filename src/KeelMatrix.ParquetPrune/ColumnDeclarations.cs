using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Unicode;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal sealed class ColumnDeclarations(SchemaElement field, LogicalType? annotation)
{
    internal LogicalType? Annotation => annotation;
    private readonly IntegerDomain? integer = field.Type is PhysicalType.Int32 or PhysicalType.Int64
        ? new IntegerDomain(field, annotation) : null;

    private readonly int maxBytes = field.Type switch
    {
        PhysicalType.FixedLenByteArray => field.TypeLength!.Value,
        PhysicalType.ByteArray => field.TypeLength / 8 ?? int.MaxValue,
        _ => int.MaxValue
    };

    private readonly int? wireBytes = field.Type switch
    {
        PhysicalType.Boolean => 1,
        PhysicalType.Int32 or PhysicalType.Float => 4,
        PhysicalType.Int64 or PhysicalType.Double => 8,
        PhysicalType.Int96 => 12,
        PhysicalType.FixedLenByteArray => field.TypeLength,
        _ => null
    };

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

    internal void ValidateStatistics(Statistics? stats, long rows, bool typeOrder,
        CancellationToken token)
    {
        bool required = field.RepetitionType == FieldRepetitionType.Required;
        bool knownValues = rows > 0 && (required || stats?.NullCount < rows);
        // A coefficient needs at least one byte, even to represent zero.
        bool emptyDomain = maxBytes == 0 && annotation is LogicalType.DecimalType;
        if (emptyDomain && knownValues) throw ParquetPruneException.Invalid();
        if (stats == null) return;
        if (stats.NullCount is < 0 || stats.NullCount > rows ||
            (required && stats.NullCount > 0))
            throw ParquetPruneException.Invalid();
        long maxValues = rows - stats.NullCount.GetValueOrDefault();
        if (stats.DistinctCount is < 0 || stats.DistinctCount > maxValues ||
            (emptyDomain && stats.DistinctCount > 0) ||
            (stats.DistinctCount == 0 && knownValues) ||
            stats.NanCount is < 0 || stats.NanCount > maxValues ||
            (stats.NanCount.HasValue && field.Type is not (PhysicalType.Float or PhysicalType.Double)) ||
            (stats.NanCount > 0 && stats.DistinctCount == 0))
            throw ParquetPruneException.Invalid();

        CheckBound(stats.Min);
        CheckBound(stats.Max);
        CheckBound(stats.MinValue);
        CheckBound(stats.MaxValue);
        if (stats.IsMinValueExact == true && stats.MinValue is null || stats.IsMaxValueExact == true && stats.MaxValue is null)
            throw ParquetPruneException.Invalid();
        if (integer != null)
        {
            integer.Validate(stats, typeOrder, maxValues);
            return;
        }

        if (field.Type == PhysicalType.ByteArray &&
            (stats.Min?.Length > maxBytes || stats.Max?.Length > maxBytes ||
            (stats.IsMinValueExact == true && stats.MinValue?.Length > maxBytes) ||
            (stats.IsMaxValueExact == true && stats.MaxValue?.Length > maxBytes)))
            throw ParquetPruneException.Invalid();

        if (annotation is LogicalType.DecimalType number)
        {
            if (maxBytes != 0) DecimalInterval.Validate(stats, typeOrder, maxValues, number.Precision, maxBytes, token);
            return;
        }

        int observed = field.Type == PhysicalType.Int96 ? 0 :
            ValidateScalarBounds(stats, field.Type!.Value, typeOrder, maxValues);
        if (field.Type is PhysicalType.ByteArray or PhysicalType.FixedLenByteArray)
        {
            long needed = Math.Max(1, stats.DistinctCount.GetValueOrDefault());
            if (needed > observed && !ByteInterval.Fits(needed, maxBytes, field.Type == PhysicalType.FixedLenByteArray,
                annotation is LogicalType.StringType, stats.Min, stats.Max,
                typeOrder ? stats.MinValue : null, typeOrder ? stats.MaxValue : null, token))
                throw ParquetPruneException.Invalid();
            return;
        }

        // A bit budget limits the number of codes. It supplies neither a
        // reduced-precision floating format nor an ordering for INT96.
        int bits = field.Type == PhysicalType.Boolean ? 1 : field.TypeLength ?? wireBytes!.Value * 8;
        long capacity = bits >= 63 ? long.MaxValue : 1L << bits;
        if (stats.DistinctCount > capacity || observed + (stats.NanCount > 0 ? 1 : 0) > capacity)
            throw ParquetPruneException.Invalid();

        void CheckBound(byte[]? value)
        {
            if (value is null) return;
            token.ThrowIfCancellationRequested();
            if (stats.NanCount > 0 && stats.DistinctCount == 1) throw ParquetPruneException.Invalid();
            if (emptyDomain || (wireBytes.HasValue && wireBytes != value.Length) || maxValues == 0 || stats.DistinctCount == 0 ||
                (stats.NanCount.HasValue && (stats.NanCount == maxValues ||
                (field.Type == PhysicalType.Float && float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(value))) ||
                (field.Type == PhysicalType.Double && double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(value))))))
                throw ParquetPruneException.Invalid();
            if (annotation is LogicalType.StringType) ValidateText(value, token);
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

    private static int ValidateScalarBounds(Statistics stats, PhysicalType type, bool typeOrder, long slots)
    {
        var lower = typeOrder ? stats.MinValue : null;
        var upper = typeOrder ? stats.MaxValue : null;
        int? Order(byte[]? a, byte[]? b, bool modern) =>
            a == null || b == null ? null : Compare(a, b, type, modern);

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

        if (type is PhysicalType.ByteArray or PhysicalType.FixedLenByteArray || stats.DistinctCount is not > 1) return distinct;
        bool floating = type is PhysicalType.Float or PhysicalType.Double;
        if (floating && !stats.NanCount.HasValue) return distinct;
        byte[]? singleton = null;
        if (Order(stats.Min, stats.Max, false) == 0) singleton = stats.Min;
        else if (Order(lower, upper, true) == 0) singleton = lower;
        else if (Order(stats.Min, upper, true) == 0) singleton = upper;
        else if (Order(lower, stats.Max, true) == 0) singleton = lower;
        else if (type == PhysicalType.Boolean)
        {
            if (Order(stats.Min, [1], false) == 0 || Order(lower, [1], true) == 0) singleton = [1];
            else if (Order(stats.Max, [0], false) == 0 || Order(upper, [0], true) == 0) singleton = [0];
        }
        if (singleton == null) return distinct;
        // TYPE_ORDER does not distinguish the two signs of zero. Each NaN slot
        // can supply at most one additional distinct value.
        int ordinaryCapacity = floating && FloatingValue(singleton, type) == 0 ? 2 : 1;
        if (stats.DistinctCount - nans > ordinaryCapacity) throw ParquetPruneException.Invalid();
        return distinct;
    }

    private static int? Compare(ReadOnlySpan<byte> min, ReadOnlySpan<byte> max, PhysicalType type, bool typeOrder)
    {
        switch (type)
        {
            case PhysicalType.Boolean:
                return (min[0] & 1).CompareTo(max[0] & 1);
            case PhysicalType.Float:
                return CompareFloating(BinaryPrimitives.ReadSingleLittleEndian(min), BinaryPrimitives.ReadSingleLittleEndian(max));
            case PhysicalType.Double:
                return CompareFloating(BinaryPrimitives.ReadDoubleLittleEndian(min), BinaryPrimitives.ReadDoubleLittleEndian(max));
            case PhysicalType.ByteArray or PhysicalType.FixedLenByteArray:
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
