using System.Buffers.Binary;
using System.Numerics;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal static class ColumnDeclarations
{
    internal static void Validate(ColumnMetaData column, SchemaElement field, bool typeOrder)
    {
        if (column.Statistics is { } stats) ValidateStatistics(stats, field, column.NumValues, typeOrder);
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
        long dictionaryPages = 0, dataPages = 0;
        bool hasV1Pages = false;
        foreach (var page in pages)
        {
            int bit = 1 << (int)page.Encoding;
            if ((declared & bit) == 0) throw ParquetPruneException.Invalid();
            if (page.PageType == PageType.DictionaryPage)
            {
                if (page.Encoding is not (Encoding.Plain or Encoding.PlainDictionary)) throw ParquetPruneException.Invalid();
                dictionaryPages += page.Count;
            }
            else
            {
                if (!SupportsValues(page.Encoding, column.Type)) throw ParquetPruneException.Invalid();
                dataPages += page.Count;
                hasV1Pages |= page.PageType == PageType.DataPage && page.Count > 0;
            }
            if (page.Count > 0) used |= bit;
        }
        if (dictionaryPages != (column.DictionaryPageOffset.HasValue ? 1 : 0)
            || (column.NumValues > 0 && dataPages == 0)
            || (column.DataPageOffset == 0 && dataPages > 0))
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

    private static void ValidateStatistics(Statistics stats, SchemaElement field, long rows, bool typeOrder)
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
        if (stats.Min is { } min && stats.Max is { } max && Reversed(min, max, field, false))
            throw ParquetPruneException.Invalid();
        if (typeOrder && stats.MinValue is { } lower && stats.MaxValue is { } upper && Reversed(lower, upper, field, true))
            throw ParquetPruneException.Invalid();

        void CheckBound(byte[]? value)
        {
            if (value is null) return;
            if ((width.HasValue && width != value.Length) || maxValues == 0 || stats.DistinctCount == 0 ||
                (stats.NanCount.HasValue && (stats.NanCount == maxValues ||
                (field.Type == PhysicalType.Float && float.IsNaN(BinaryPrimitives.ReadSingleLittleEndian(value))) ||
                (field.Type == PhysicalType.Double && double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(value))))))
                throw ParquetPruneException.Invalid();
        }
    }

    private static bool Reversed(ReadOnlySpan<byte> min, ReadOnlySpan<byte> max, SchemaElement field, bool typeOrder)
    {
        bool unsigned = typeOrder && (field.LogicalType is LogicalType.IntType { IsSigned: false } ||
            field.ConvertedType is >= ConvertedType.Uint8 and <= ConvertedType.Uint64);
        switch (field.Type)
        {
            case PhysicalType.Boolean:
                return (min[0] & 1) > (max[0] & 1);
            case PhysicalType.Int32:
                return unsigned ? BinaryPrimitives.ReadUInt32LittleEndian(min) > BinaryPrimitives.ReadUInt32LittleEndian(max)
                    : BinaryPrimitives.ReadInt32LittleEndian(min) > BinaryPrimitives.ReadInt32LittleEndian(max);
            case PhysicalType.Int64:
                return unsigned ? BinaryPrimitives.ReadUInt64LittleEndian(min) > BinaryPrimitives.ReadUInt64LittleEndian(max)
                    : BinaryPrimitives.ReadInt64LittleEndian(min) > BinaryPrimitives.ReadInt64LittleEndian(max);
            case PhysicalType.Float:
                return BinaryPrimitives.ReadSingleLittleEndian(min) > BinaryPrimitives.ReadSingleLittleEndian(max);
            case PhysicalType.Double:
                return BinaryPrimitives.ReadDoubleLittleEndian(min) > BinaryPrimitives.ReadDoubleLittleEndian(max);
            case PhysicalType.ByteArray or PhysicalType.FixedLenByteArray when typeOrder:
                if (field.LogicalType is LogicalType.DecimalType || field.ConvertedType == ConvertedType.Decimal)
                    return new BigInteger(min, isBigEndian: true) > new BigInteger(max, isBigEndian: true);
                return min.SequenceCompareTo(max) > 0;
            default:
                return false;
        }
    }
}
