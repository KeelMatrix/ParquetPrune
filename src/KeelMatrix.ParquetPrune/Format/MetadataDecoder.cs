// Copyright (c) clast-project. All rights reserved.
// Adapted by KeelMatrix for bounded, internal footer projection.
// Licensed under the Apache License, Version 2.0. See licenses/EngineeredWood/LICENSE for license information.

using KeelMatrix.ParquetPrune;
using EngineeredWood.Compression;
using EngineeredWood.Parquet.Thrift;

namespace EngineeredWood.Parquet.Metadata;

/// <summary>
/// Decodes Parquet file metadata from Thrift Compact Protocol bytes.
/// </summary>
internal static class MetadataDecoder
{
    /// <summary>
    /// Decodes a <see cref="FileMetaData"/> from the raw Thrift-encoded footer bytes.
    /// </summary>
    public static FileMetaData DecodeFileMetaData(ReadOnlySpan<byte> data, CancellationToken token = default)
    {
        var reader = new ThriftCompactReader(data, token);
        var result = ReadFileMetaData(ref reader);
        if (reader.Remaining != 0) throw new ParquetFormatException("Trailing footer data");
        return result;
    }

    private static FileMetaData ReadFileMetaData(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        int? version = null;
        IReadOnlyList<SchemaElement>? schema = null;
        long? numRows = null;
        IReadOnlyList<RowGroup>? rowGroups = null;
        IReadOnlyList<KeyValue>? keyValueMetadata = null;
        string? createdBy = null;
        IReadOnlyList<ColumnOrder>? columnOrders = null;

        while (true)
        {
            var (type, fieldId) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fieldId)
            {
                case 1 when type == ThriftType.I32: // version: i32
                    version = reader.ReadZigZagInt32();
                    break;
                case 2 when type == ThriftType.List: // schema: list<SchemaElement>
                    schema = ReadSchemaList(ref reader);
                    break;
                case 3 when type == ThriftType.I64: // num_rows: i64
                    numRows = reader.ReadZigZagInt64();
                    break;
                case 4 when type == ThriftType.List: // row_groups: list<RowGroup>
                    rowGroups = ReadRowGroupList(ref reader);
                    break;
                case 5 when type == ThriftType.List: // key_value_metadata: list<KeyValue>
                    keyValueMetadata = ReadKeyValueList(ref reader);
                    break;
                case 6 when type == ThriftType.Binary: // created_by: string
                    createdBy = reader.ReadString();
                    break;
                case 7 when type == ThriftType.List: // column_orders: list<ColumnOrder>
                    columnOrders = ReadColumnOrderList(ref reader);
                    break;
                case >= 1 and <= 7: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }

        reader.PopStruct();

        return new FileMetaData
        {
            Version = version ?? throw new ParquetFormatException("FileMetaData missing required field: version"),
            Schema = schema ?? throw new ParquetFormatException("FileMetaData missing required field: schema"),
            NumRows = numRows ?? throw new ParquetFormatException("FileMetaData missing required field: num_rows"),
            RowGroups = rowGroups ?? throw new ParquetFormatException("FileMetaData missing required field: row_groups"),
            KeyValueMetadata = keyValueMetadata,
            CreatedBy = createdBy,
            ColumnOrders = columnOrders,
        };
    }

    private static ColumnOrder[] ReadColumnOrderList(ref ThriftCompactReader reader)
    {
        var (elemType, count) = reader.ReadBoundedListHeader(1024);
        if (elemType != ThriftType.Struct) throw new ParquetFormatException("Unexpected list element type");
        var array = new ColumnOrder[count];
        for (int i = 0; i < count; i++)
        {
            array[i] = ReadColumnOrder(ref reader);
        }
        return array;
    }

    /// <summary>
    /// Reads a single <c>ColumnOrder</c> union. The union is encoded as a struct
    /// with exactly one (empty-struct) field set; an unrecognized or absent
    /// member causes a refusal.
    /// </summary>
    private static ColumnOrder ReadColumnOrder(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        var order = ColumnOrder.Undefined;
        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            if (order != ColumnOrder.Undefined || (fid is >= 1 and <= 3 && type != ThriftType.Struct))
                throw ParquetPruneException.Invalid();
            order = fid switch
            {
                1 => ColumnOrder.TypeDefined,
                2 => ColumnOrder.Ieee754TotalOrder,
                3 => ColumnOrder.Int96TimestampOrder,
                _ => throw new NotSupportedException("Unknown column order")
            };
            SkipEmptyStruct(ref reader);
        }

        reader.PopStruct();
        return order != ColumnOrder.Undefined ? order : throw new ParquetFormatException("Empty column order.");
    }

    private static SchemaElement[] ReadSchemaList(ref ThriftCompactReader reader)
    {
        var (elemType, count) = reader.ReadBoundedListHeader(1025);
        if (elemType != ThriftType.Struct) throw new ParquetFormatException("Unexpected list element type");
        var array = new SchemaElement[count];
        for (int i = 0; i < count; i++)
        {
            array[i] = ReadSchemaElement(ref reader);
        }
        return array;
    }

    private static SchemaElement ReadSchemaElement(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        string? name = null;
        PhysicalType? physicalType = null;
        int? typeLength = null;
        FieldRepetitionType? repetitionType = null;
        int? numChildren = null;
        ConvertedType? convertedType = null;
        int? scale = null;
        int? precision = null;
        int? fieldId = null;
        LogicalType? logicalType = null;

        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fid)
            {
                case 1 when type == ThriftType.I32: // type: PhysicalType enum (i32)
                    physicalType = (PhysicalType)reader.ReadZigZagInt32();
                    break;
                case 2 when type == ThriftType.I32: // type_length: i32
                    typeLength = reader.ReadZigZagInt32();
                    break;
                case 3 when type == ThriftType.I32: // repetition_type: FieldRepetitionType enum (i32)
                    repetitionType = (FieldRepetitionType)reader.ReadZigZagInt32();
                    break;
                case 4 when type == ThriftType.Binary: // name: string
                    name = reader.ReadString(4096);
                    break;
                case 5 when type == ThriftType.I32: // num_children: i32
                    numChildren = reader.ReadZigZagInt32();
                    break;
                case 6 when type == ThriftType.I32: // converted_type: ConvertedType enum (i32)
                    convertedType = (ConvertedType)reader.ReadZigZagInt32();
                    break;
                case 7 when type == ThriftType.I32: // scale: i32
                    scale = reader.ReadZigZagInt32();
                    break;
                case 8 when type == ThriftType.I32: // precision: i32
                    precision = reader.ReadZigZagInt32();
                    break;
                case 9 when type == ThriftType.I32: // field_id: i32
                    fieldId = reader.ReadZigZagInt32();
                    break;
                case 10 when type == ThriftType.Struct: // logicalType: LogicalType union
                    logicalType = ReadLogicalType(ref reader);
                    break;
                case >= 1 and <= 10: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }

        reader.PopStruct();

        return new SchemaElement
        {
            Name = name ?? throw new ParquetFormatException("SchemaElement missing required field: name"),
            Type = physicalType,
            TypeLength = typeLength,
            RepetitionType = repetitionType,
            NumChildren = numChildren,
            ConvertedType = convertedType,
            Scale = scale,
            Precision = precision,
            FieldId = fieldId,
            LogicalType = logicalType,
        };
    }

    // Cached singletons for parameterless LogicalType variants.
    private static readonly LogicalType CachedString = new LogicalType.StringType();
    private static readonly LogicalType CachedMap = new LogicalType.MapType();
    private static readonly LogicalType CachedList = new LogicalType.ListType();
    private static readonly LogicalType CachedEnum = new LogicalType.EnumType();
    private static readonly LogicalType CachedDate = new LogicalType.DateType();
    private static readonly LogicalType CachedJson = new LogicalType.JsonType();
    private static readonly LogicalType CachedBson = new LogicalType.BsonType();
    private static readonly LogicalType CachedUuid = new LogicalType.UuidType();
    private static readonly LogicalType CachedFloat16 = new LogicalType.Float16Type();
    private static readonly LogicalType CachedVariant = new LogicalType.VariantType();
    private static readonly LogicalType CachedNull = new LogicalType.NullType();

    private static LogicalType ReadLogicalType(ref ThriftCompactReader reader)
    {
        // LogicalType is a Thrift union — exactly one field is set.
        // Each field is a struct (possibly empty) identified by field ID.
        reader.PushStruct();

        LogicalType? result = null;
        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            if (result is not null) throw new ParquetFormatException("LogicalType union has multiple members");


            switch (fid)
            {
                case 1 when type == ThriftType.Struct: // STRING
                    SkipEmptyStruct(ref reader);
                    result = CachedString;
                    break;
                case 2 when type == ThriftType.Struct: // MAP
                    SkipEmptyStruct(ref reader);
                    result = CachedMap;
                    break;
                case 3 when type == ThriftType.Struct: // LIST
                    SkipEmptyStruct(ref reader);
                    result = CachedList;
                    break;
                case 4 when type == ThriftType.Struct: // ENUM
                    SkipEmptyStruct(ref reader);
                    result = CachedEnum;
                    break;
                case 5 when type == ThriftType.Struct: // DECIMAL
                    result = ReadDecimalLogicalType(ref reader);
                    break;
                case 6 when type == ThriftType.Struct: // DATE
                    SkipEmptyStruct(ref reader);
                    result = CachedDate;
                    break;
                case 7 when type == ThriftType.Struct: // TIME
                    result = ReadTimeLogicalType(ref reader);
                    break;
                case 8 when type == ThriftType.Struct: // TIMESTAMP
                    result = ReadTimestampLogicalType(ref reader);
                    break;
                case 10 when type == ThriftType.Struct: // INTEGER
                    result = ReadIntLogicalType(ref reader);
                    break;
                case 11 when type == ThriftType.Struct: // UNKNOWN (NullType)
                    SkipEmptyStruct(ref reader);
                    result = CachedNull;
                    break;
                case 12 when type == ThriftType.Struct: // JSON
                    SkipEmptyStruct(ref reader);
                    result = CachedJson;
                    break;
                case 13 when type == ThriftType.Struct: // BSON
                    SkipEmptyStruct(ref reader);
                    result = CachedBson;
                    break;
                case 14 when type == ThriftType.Struct: // UUID
                    SkipEmptyStruct(ref reader);
                    result = CachedUuid;
                    break;
                case 15 when type == ThriftType.Struct: // FLOAT16
                    SkipEmptyStruct(ref reader);
                    result = CachedFloat16;
                    break;
                case 16 when type == ThriftType.Struct: // VARIANT
                    SkipEmptyStruct(ref reader);
                    result = CachedVariant;
                    break;
                case 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 10 or 11 or 12 or 13 or 14 or 15 or 16: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unknown logical type.");
            }
        }
        reader.PopStruct();
        return result ?? throw new ParquetFormatException("Empty logical type.");
    }

    private static void SkipEmptyStruct(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        while (true)
        {
            var (type, _) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            throw new NotSupportedException("Nonempty logical/order marker struct");
        }
        reader.PopStruct();
    }

    private static LogicalType.DecimalType ReadDecimalLogicalType(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        int? scale = null;
        int? precision = null;
        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            switch (fid)
            {
                case 1 when type == ThriftType.I32: scale = reader.ReadZigZagInt32(); break;
                case 2 when type == ThriftType.I32: precision = reader.ReadZigZagInt32(); break;
                case 1 or 2: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }
        reader.PopStruct();
        return new LogicalType.DecimalType(scale ?? throw ParquetPruneException.Invalid(), precision ?? throw ParquetPruneException.Invalid());
    }

    /// <summary>
    /// Reads the <c>TimeUnit</c> union. Null when no member is one this reader knows — a unit added
    /// after it — so the caller can treat the whole TIME/TIMESTAMP as unrecognized rather than guess a
    /// unit and misread the values (parquet-format 2.14, GH-606).
    /// </summary>
    private static TimeUnit? ReadTimeUnit(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        TimeUnit? unit = null;
        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            if (unit != null) throw ParquetPruneException.Invalid();
            switch (fid)
            {
                case 1 when type == ThriftType.Struct: SkipEmptyStruct(ref reader); unit = TimeUnit.Millis; break;
                case 2 when type == ThriftType.Struct: SkipEmptyStruct(ref reader); unit = TimeUnit.Micros; break;
                case 3 when type == ThriftType.Struct: SkipEmptyStruct(ref reader); unit = TimeUnit.Nanos; break;
                case 1 or 2 or 3: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }
        reader.PopStruct();
        return unit;
    }

    /// <summary>
    /// Reads the required UTC flag and unit for a TIME annotation.
    /// </summary>
    private static LogicalType ReadTimeLogicalType(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        bool? isAdjustedToUtc = null;
        TimeUnit? unit = null;
        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            switch (fid)
            {
                case 1 when type is ThriftType.BooleanTrue or ThriftType.BooleanFalse: isAdjustedToUtc = reader.ReadBool(); break;
                case 2 when type == ThriftType.Struct: unit = ReadTimeUnit(ref reader); break;
                case 1 or 2: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }
        reader.PopStruct();
        return new LogicalType.TimeType(isAdjustedToUtc ?? throw ParquetPruneException.Invalid(), unit ?? throw ParquetPruneException.Invalid());
    }

    /// <summary>
    /// Reads the required UTC flag and unit for a TIMESTAMP annotation.
    /// </summary>
    private static LogicalType ReadTimestampLogicalType(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        bool? isAdjustedToUtc = null;
        TimeUnit? unit = null;
        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            switch (fid)
            {
                case 1 when type is ThriftType.BooleanTrue or ThriftType.BooleanFalse: isAdjustedToUtc = reader.ReadBool(); break;
                case 2 when type == ThriftType.Struct: unit = ReadTimeUnit(ref reader); break;
                case 1 or 2: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }
        reader.PopStruct();
        return new LogicalType.TimestampType(isAdjustedToUtc ?? throw ParquetPruneException.Invalid(), unit ?? throw ParquetPruneException.Invalid());
    }

    private static LogicalType.IntType ReadIntLogicalType(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        int? bitWidth = null;
        bool? isSigned = null;
        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            switch (fid)
            {
                case 1 when type == ThriftType.Byte: bitWidth = checked((int)reader.ReadByte()); break;
                case 2 when type is ThriftType.BooleanTrue or ThriftType.BooleanFalse: isSigned = reader.ReadBool(); break;
                case 1 or 2: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }
        reader.PopStruct();
        return new LogicalType.IntType(bitWidth ?? throw new ParquetFormatException("Integer bit width missing"), isSigned ?? throw new ParquetFormatException("Integer signedness missing"));
    }

    private static RowGroup[] ReadRowGroupList(ref ThriftCompactReader reader)
    {
        var (elemType, count) = reader.ReadBoundedListHeader(4096);
        if (elemType != ThriftType.Struct) throw new ParquetFormatException("Unexpected list element type");
        var array = new RowGroup[count];
        for (int i = 0; i < count; i++)
        {
            array[i] = ReadRowGroup(ref reader);
        }
        return array;
    }

    private static RowGroup ReadRowGroup(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        IReadOnlyList<ColumnChunk>? columns = null;
        long? totalByteSize = null;
        long? numRows = null;
        IReadOnlyList<SortingColumn>? sortingColumns = null;
        long? totalCompressedSize = null;
        short? ordinal = null;

        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fid)
            {
                case 1 when type == ThriftType.List: // columns: list<ColumnChunk>
                    columns = ReadColumnChunkList(ref reader);
                    break;
                case 2 when type == ThriftType.I64: // total_byte_size: i64
                    totalByteSize = reader.ReadZigZagInt64();
                    break;
                case 3 when type == ThriftType.I64: // num_rows: i64
                    numRows = reader.ReadZigZagInt64();
                    break;
                case 4 when type == ThriftType.List: // sorting_columns: list<SortingColumn>
                    sortingColumns = ReadSortingColumnList(ref reader);
                    break;
                case 5 when type == ThriftType.I64: // file_offset
                    reader.ReadZigZagInt64();
                    break;
                case 6 when type == ThriftType.I64: // total_compressed_size: i64
                    totalCompressedSize = reader.ReadZigZagInt64();
                    break;
                case 7 when type == ThriftType.I16: // ordinal: i16
                    ordinal = reader.ReadI16();
                    break;
                case >= 1 and <= 7: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }

        reader.PopStruct();

        return new RowGroup
        {
            Columns = columns ?? throw new ParquetFormatException("RowGroup missing required field: columns"),
            TotalByteSize = totalByteSize ?? throw new ParquetFormatException("RowGroup missing required field: total_byte_size"),
            NumRows = numRows ?? throw new ParquetFormatException("RowGroup missing required field: num_rows"),
            SortingColumns = sortingColumns,
            TotalCompressedSize = totalCompressedSize,
            Ordinal = ordinal,
        };
    }

    private static ColumnChunk[] ReadColumnChunkList(ref ThriftCompactReader reader)
    {
        var (elemType, count) = reader.ReadBoundedListHeader(1024);
        reader.CountChunks(count);
        if (elemType != ThriftType.Struct) throw new ParquetFormatException("Unexpected list element type");
        var array = new ColumnChunk[count];
        for (int i = 0; i < count; i++)
        {
            array[i] = ReadColumnChunk(ref reader);
        }
        return array;
    }

    private static ColumnChunk ReadColumnChunk(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        string? filePath = null;
        long? fileOffset = null;
        ColumnMetaData? metaData = null;
        long? offsetIndexOffset = null;
        int? offsetIndexLength = null;
        long? columnIndexOffset = null;
        int? columnIndexLength = null;

        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fid)
            {
                case 1 when type == ThriftType.Binary: // file_path: string
                    filePath = reader.ReadString();
                    break;
                case 2 when type == ThriftType.I64: // file_offset: i64
                    fileOffset = reader.ReadZigZagInt64();
                    break;
                case 3 when type == ThriftType.Struct: // meta_data: ColumnMetaData
                    metaData = ReadColumnMetaData(ref reader);
                    break;
                case 4 when type == ThriftType.I64: // offset_index_offset: i64
                    offsetIndexOffset = reader.ReadZigZagInt64();
                    break;
                case 5 when type == ThriftType.I32: // offset_index_length: i32
                    offsetIndexLength = reader.ReadZigZagInt32();
                    break;
                case 6 when type == ThriftType.I64: // column_index_offset: i64
                    columnIndexOffset = reader.ReadZigZagInt64();
                    break;
                case 7 when type == ThriftType.I32: // column_index_length: i32
                    columnIndexLength = reader.ReadZigZagInt32();
                    break;
                case >= 1 and <= 7: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }

        reader.PopStruct();

        return new ColumnChunk
        {
            FilePath = filePath,
            FileOffset = fileOffset ?? throw new ParquetFormatException("ColumnChunk missing required field: file_offset"),
            MetaData = metaData,
            OffsetIndexOffset = offsetIndexOffset,
            OffsetIndexLength = offsetIndexLength,
            ColumnIndexOffset = columnIndexOffset,
            ColumnIndexLength = columnIndexLength,
        };
    }

    private static ColumnMetaData ReadColumnMetaData(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        PhysicalType? physicalType = null;
        IReadOnlyList<Encoding>? encodings = null;
        IReadOnlyList<string>? pathInSchema = null;
        CompressionCodec? codec = null;
        long? numValues = null;
        long? totalUncompressedSize = null;
        long? totalCompressedSize = null;
        long? dataPageOffset = null;
        long? indexPageOffset = null;
        long? dictionaryPageOffset = null;
        Statistics? statistics = null;
        IReadOnlyList<PageEncodingStats>? encodingStats = null;
        long? bloomFilterOffset = null;
        int? bloomFilterLength = null;
        long? symbolTablePageOffset = null;
        int? symbolTablePageLength = null;

        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fid)
            {
                case 1 when type == ThriftType.I32: // type: PhysicalType
                    physicalType = (PhysicalType)reader.ReadZigZagInt32();
                    break;
                case 2 when type == ThriftType.List: // encodings: list<Encoding>
                    encodings = ReadEncodingList(ref reader);
                    break;
                case 3 when type == ThriftType.List: // path_in_schema: list<string>
                    pathInSchema = ReadStringList(ref reader);
                    break;
                case 4 when type == ThriftType.I32: // codec: CompressionCodec
                    codec = ParquetCodecFromThrift(reader.ReadZigZagInt32());
                    break;
                case 5 when type == ThriftType.I64: // num_values: i64
                    numValues = reader.ReadZigZagInt64();
                    break;
                case 6 when type == ThriftType.I64: // total_uncompressed_size: i64
                    totalUncompressedSize = reader.ReadZigZagInt64();
                    break;
                case 7 when type == ThriftType.I64: // total_compressed_size: i64
                    totalCompressedSize = reader.ReadZigZagInt64();
                    break;
                case 8 when type == ThriftType.List: throw new NotSupportedException("Column key/value metadata is outside projection profile");
                case 9 when type == ThriftType.I64: // data_page_offset: i64
                    dataPageOffset = reader.ReadZigZagInt64();
                    break;
                case 10 when type == ThriftType.I64: // index_page_offset: i64
                    indexPageOffset = reader.ReadZigZagInt64();
                    break;
                case 11 when type == ThriftType.I64: // dictionary_page_offset: i64
                    dictionaryPageOffset = reader.ReadZigZagInt64();
                    break;
                case 12 when type == ThriftType.Struct: // statistics: Statistics
                    statistics = ReadStatistics(ref reader);
                    break;
                case 13 when type == ThriftType.List: // encoding_stats: list<PageEncodingStats>
                    encodingStats = ReadPageEncodingStatsList(ref reader);
                    break;
                case 14 when type == ThriftType.I64: // bloom_filter_offset: i64
                    bloomFilterOffset = reader.ReadZigZagInt64();
                    break;
                case 15 when type == ThriftType.I32: // bloom_filter_length: i32
                    bloomFilterLength = checked((int)reader.ReadZigZagInt32());
                    break;
                case 16 when type == ThriftType.Struct: // SizeStatistics: optional allocation/filter estimates only.
                    // parquet-format 2.14.0 defines these as redundant size/null histograms.
                    // Explicitly allow dropping this optional optimization, not arbitrary metadata.
                    ReadSizeStatistics(ref reader);
                    break;
                case 18 when type == ThriftType.I64: // symbol_table_page_offset: i64 (FSST proposal)
                    symbolTablePageOffset = reader.ReadZigZagInt64();
                    break;
                case 19 when type == ThriftType.I32: // symbol_table_page_length: i32 (FSST proposal)
                    symbolTablePageLength = checked((int)reader.ReadZigZagInt32());
                    break;
                case >= 1 and <= 16 or 18 or 19: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unknown column metadata.");
            }
        }

        reader.PopStruct();

        return new ColumnMetaData
        {
            Type = physicalType ?? throw new ParquetFormatException("ColumnMetaData missing required field: type"),
            Encodings = encodings ?? throw new ParquetFormatException("ColumnMetaData missing required field: encodings"),
            PathInSchema = pathInSchema ?? throw ParquetPruneException.Invalid(),
            Codec = codec ?? throw new ParquetFormatException("ColumnMetaData missing required field: codec"),
            NumValues = numValues ?? throw new ParquetFormatException("ColumnMetaData missing required field: num_values"),
            TotalUncompressedSize = totalUncompressedSize ?? throw new ParquetFormatException("ColumnMetaData missing required field: total_uncompressed_size"),
            TotalCompressedSize = totalCompressedSize ?? throw new ParquetFormatException("ColumnMetaData missing required field: total_compressed_size"),
            DataPageOffset = dataPageOffset ?? throw new ParquetFormatException("ColumnMetaData missing required field: data_page_offset"),
            IndexPageOffset = indexPageOffset,
            DictionaryPageOffset = dictionaryPageOffset,
            Statistics = statistics,
            EncodingStats = encodingStats,
            BloomFilterOffset = bloomFilterOffset,
            BloomFilterLength = bloomFilterLength,
            SymbolTablePageOffset = symbolTablePageOffset,
            SymbolTablePageLength = symbolTablePageLength,
        };
    }

    private static void ReadSizeStatistics(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        while (true)
        {
            var (wire, field) = reader.ReadFieldHeader();
            if (wire == ThriftType.Stop) break;
            if (field == 1 && wire == ThriftType.I64)
            {
                if (reader.ReadZigZagInt64() < 0) throw ParquetPruneException.Invalid();
            }
            else if (field is 2 or 3 && wire == ThriftType.List)
            {
                var (type, count) = reader.ReadBoundedListHeader();
                if (type != ThriftType.I64) throw ParquetPruneException.Invalid();
                for (int i = 0; i < count; i++)
                    if (reader.ReadZigZagInt64() < 0) throw ParquetPruneException.Invalid();
            }
            else if (field is >= 1 and <= 3) throw ParquetPruneException.Invalid();
            else throw new NotSupportedException();
        }
        reader.PopStruct();
    }

    private static Statistics ReadStatistics(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        byte[]? max = null;
        byte[]? min = null;
        long? nullCount = null;
        long? distinctCount = null;
        byte[]? maxValue = null;
        byte[]? minValue = null;
        bool? isMaxValueExact = null;
        bool? isMinValueExact = null;
        long? nanCount = null;

        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fid)
            {
                case 1 when type == ThriftType.Binary: // max: binary (deprecated)
                    max = reader.ReadBinary().ToArray();
                    break;
                case 2 when type == ThriftType.Binary: // min: binary (deprecated)
                    min = reader.ReadBinary().ToArray();
                    break;
                case 3 when type == ThriftType.I64: // null_count: i64
                    nullCount = reader.ReadZigZagInt64();
                    break;
                case 4 when type == ThriftType.I64: // distinct_count: i64
                    distinctCount = reader.ReadZigZagInt64();
                    break;
                case 5 when type == ThriftType.Binary: // max_value: binary
                    maxValue = reader.ReadBinary().ToArray();
                    break;
                case 6 when type == ThriftType.Binary: // min_value: binary
                    minValue = reader.ReadBinary().ToArray();
                    break;
                case 7 when type is ThriftType.BooleanTrue or ThriftType.BooleanFalse: // is_max_value_exact: bool
                    isMaxValueExact = reader.ReadBool();
                    break;
                case 8 when type is ThriftType.BooleanTrue or ThriftType.BooleanFalse: // is_min_value_exact: bool
                    isMinValueExact = reader.ReadBool();
                    break;
                case 9 when type == ThriftType.I64: // nan_count: i64 (PARQUET-2249)
                    nanCount = reader.ReadZigZagInt64();
                    break;
                case >= 1 and <= 9: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }

        reader.PopStruct();

        return new Statistics
        {
            Max = max,
            Min = min,
            NullCount = nullCount,
            DistinctCount = distinctCount,
            MaxValue = maxValue,
            MinValue = minValue,
            IsMaxValueExact = isMaxValueExact,
            IsMinValueExact = isMinValueExact,
            NanCount = nanCount,
        };
    }

    private static Encoding[] ReadEncodingList(ref ThriftCompactReader reader)
    {
        var (elementType, count) = reader.ReadBoundedListHeader();
        if (elementType != ThriftType.I32) throw new ParquetFormatException("Encoding list type");
        var array = new Encoding[count];
        for (int i = 0; i < count; i++)
            array[i] = (Encoding)reader.ReadZigZagInt32();
        return array;
    }

    private static PageEncodingStats[] ReadPageEncodingStatsList(ref ThriftCompactReader reader)
    {
        var (type, count) = reader.ReadBoundedListHeader();
        if (type != ThriftType.Struct) throw ParquetPruneException.Invalid();
        var entries = new PageEncodingStats[count];
        for (int i = 0; i < count; i++) entries[i] = ReadPageEncodingStats(ref reader);
        return entries;
    }

    private static PageEncodingStats ReadPageEncodingStats(ref ThriftCompactReader reader)
    {
        reader.PushStruct();
        int? page = null, encoding = null, count = null;
        while (true)
        {
            var (type, id) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;
            if (id is < 1 or > 3) throw new NotSupportedException();
            if (type != ThriftType.I32) throw ParquetPruneException.Invalid();
            switch (id)
            {
                case 1: page = reader.ReadZigZagInt32(); break;
                case 2: encoding = reader.ReadZigZagInt32(); break;
                case 3: count = reader.ReadZigZagInt32(); break;
            }
        }
        reader.PopStruct();
        if (page == null || encoding == null || count is null or < 0) throw ParquetPruneException.Invalid();
        if (page is not (0 or 2 or 3) || encoding is < 0 or > 9 or 1) throw new NotSupportedException();
        return new PageEncodingStats((PageType)page.Value, (Encoding)encoding.Value, count.Value);
    }

    private static string[] ReadStringList(ref ThriftCompactReader reader)
    {
        var (elementType, count) = reader.ReadBoundedListHeader();
        if (elementType != ThriftType.Binary) throw new ParquetFormatException("String list type");
        var array = new string[count];
        for (int i = 0; i < count; i++)
            array[i] = reader.ReadString(4096);
        return array;
    }

    private static KeyValue[] ReadKeyValueList(ref ThriftCompactReader reader)
    {
        var (elemType, count) = reader.ReadBoundedListHeader();
        if (elemType != ThriftType.Struct) throw new ParquetFormatException("Unexpected list element type");
        var array = new KeyValue[count];
        for (int i = 0; i < count; i++)
        {
            array[i] = ReadKeyValue(ref reader);
        }
        return array;
    }

    private static KeyValue ReadKeyValue(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        string? key = null;
        string? value = null;

        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fid)
            {
                case 1 when type == ThriftType.Binary: key = reader.ReadString(); break;
                case 2 when type == ThriftType.Binary: value = reader.ReadString(1_400_000); break;
                case 1 or 2: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }

        reader.PopStruct();

        return new KeyValue(
            key ?? throw new ParquetFormatException("KeyValue missing required field: key"),
            value);
    }

    private static SortingColumn[] ReadSortingColumnList(ref ThriftCompactReader reader)
    {
        var (elemType, count) = reader.ReadBoundedListHeader();
        if (elemType != ThriftType.Struct) throw new ParquetFormatException("Unexpected list element type");
        var array = new SortingColumn[count];
        for (int i = 0; i < count; i++)
        {
            array[i] = ReadSortingColumn(ref reader);
        }
        return array;
    }

    private static SortingColumn ReadSortingColumn(ref ThriftCompactReader reader)
    {
        reader.PushStruct();

        int? columnIndex = null;
        bool? descending = null;
        bool? nullsFirst = null;

        while (true)
        {
            var (type, fid) = reader.ReadFieldHeader();
            if (type == ThriftType.Stop) break;

            switch (fid)
            {
                case 1 when type == ThriftType.I32: columnIndex = reader.ReadZigZagInt32(); break;
                case 2 when type is ThriftType.BooleanTrue or ThriftType.BooleanFalse: descending = reader.ReadBool(); break;
                case 3 when type is ThriftType.BooleanTrue or ThriftType.BooleanFalse: nullsFirst = reader.ReadBool(); break;
                case 1 or 2 or 3: throw ParquetPruneException.Invalid();
                default: throw new NotSupportedException("Unsupported Thrift metadata field in projection profile");
            }
        }

        reader.PopStruct();

        return new SortingColumn(columnIndex ?? throw ParquetPruneException.Invalid(), descending ?? throw ParquetPruneException.Invalid(), nullsFirst ?? throw ParquetPruneException.Invalid());
    }

    /// <summary>
    /// Maps a Parquet Thrift CompressionCodec integer to the shared <see cref="CompressionCodec"/> enum.
    /// </summary>
    private static CompressionCodec ParquetCodecFromThrift(int thriftValue) => thriftValue switch
    {
        0 => CompressionCodec.Uncompressed,
        1 => CompressionCodec.Snappy,
        2 => CompressionCodec.Gzip,
        3 => CompressionCodec.Lzo,
        4 => CompressionCodec.Brotli,
        5 => CompressionCodec.Lz4Hadoop,
        6 => CompressionCodec.Zstd,
        7 => CompressionCodec.Lz4,
        _ => throw new NotSupportedException("Unknown compression codec."),
    };
}
