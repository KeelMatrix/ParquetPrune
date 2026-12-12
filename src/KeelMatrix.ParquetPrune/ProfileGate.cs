using TimeUnit = EngineeredWood.Parquet.Metadata.TimeUnit;
using System.Buffers.Binary;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal static class ProfileGate
{
    internal static void Validate(FileMetaData meta, HashSet<string> keep, long bodyEnd, CancellationToken token)
    {
        Require(meta.Version is 1 or 2, "unknown Parquet version");
        ValidateSchemaTree(meta.Schema);
        var root = meta.Schema[0];
        Require(root.Type is null && root.NumChildren == meta.Schema.Count - 1
            && root.RepetitionType is null or FieldRepetitionType.Required && root.TypeLength is null && root.Scale is null && root.Precision is null
            && root.LogicalType is null && root.ConvertedType is null && root.FieldId is null,
            "flat unannotated root required");
        var fields = meta.Schema.Skip(1).ToArray();
        if (fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length) throw ParquetPruneException.Invalid();
        Require(fields.All(f => f.Type is not null && f.NumChildren is null or 0
            && f.RepetitionType is FieldRepetitionType.Optional or FieldRepetitionType.Required
            && System.Text.Encoding.UTF8.GetByteCount(f.Name) is > 0 and <= 4096), "flat input field/name required");
        var annotations = fields.Select(ResolveAnnotation).ToArray();
        if ((long)meta.RowGroups.Count * fields.Length > 16384) throw ParquetPruneException.Limit();
        if (meta.ColumnOrders?.Count is int count && count != fields.Length) throw ParquetPruneException.Invalid();
        Require(meta.ColumnOrders is null || meta.ColumnOrders.All(o => o == ColumnOrder.TypeDefined), "unsupported column order");
        if (meta.NumRows < 0 || meta.RowGroups.Any(g => g.NumRows < 0) || meta.RowGroups.Sum(g => g.NumRows) != meta.NumRows) throw ParquetPruneException.Invalid();
        foreach (var group in meta.RowGroups)
        {
            token.ThrowIfCancellationRequested();
            if (group.Columns.Count != fields.Length || group.SortingColumns?.Any(s => s.ColumnIndex < 0 || s.ColumnIndex >= fields.Length) == true) throw ParquetPruneException.Invalid();
            for (int i = 0; i < fields.Length; i++)
            {
                var chunk = group.Columns[i];
                var column = chunk.MetaData ?? throw Unsupported("missing column metadata");
                Require(chunk.FilePath is null, "external column");
                if (!(column.Type == fields[i].Type
                    && column.PathInSchema is { Count: 1 } && column.PathInSchema[0] == fields[i].Name
                    && column.NumValues == group.NumRows)) throw ParquetPruneException.Invalid();
                Require(column.Codec is EngineeredWood.Compression.CompressionCodec.Uncompressed or EngineeredWood.Compression.CompressionCodec.Snappy or EngineeredWood.Compression.CompressionCodec.Gzip or EngineeredWood.Compression.CompressionCodec.Zstd, "compression profile");
                Require(column.SymbolTablePageOffset is null && column.SymbolTablePageLength is null && column.IndexPageOffset is null,
                    "unsupported page feature");
                if (column.Statistics is { } stats)
                    ColumnDeclarations.ValidateStatistics(stats, fields[i], annotations[i], column.NumValues, meta.ColumnOrders != null, token);
            }
        }

        ChunkAdmission.Validate(meta, bodyEnd, token);
        var signatures = new string?[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var signature = ParquetSignature(fields[i], annotations[i]);
            if (keep.Contains(fields[i].Name))
                signatures[i] = signature ?? throw Unsupported("retained field type");
        }

        var metadata = meta.KeyValueMetadata ?? Array.Empty<KeyValue>();
        Require(metadata.Count <= 1 && metadata.All(kv => kv.Key == "ARROW:schema"),
            "unknown or duplicate application metadata");
        if (metadata.Count == 0) return;
        var encoded = metadata[0].Value;
        var bytes = DecodeArrowValue(encoded, token);
        // Arrow's schema-only IPC message must occupy the complete stored value. Bound the
        // length before handing bytes to the released reader; no payload batches are read.
        var first = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        var prefix = first == -1 ? 8 : 4;
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(prefix - 4));
        if (length <= 0 || length != bytes.Length - prefix) throw ParquetPruneException.Invalid();
        ArrowEnvelopeGate.Validate(bytes.AsSpan(prefix), fields.Length, token);
        using var reader = new ArrowStreamReader((ReadOnlyMemory<byte>)bytes);
        var schema = reader.Schema;
        Require(!schema.HasMetadata && schema.FieldsList.Count == fields.Length,
            "Arrow schema metadata or field count");
        for (int i = 0; i < fields.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var arrow = schema.FieldsList[i];
            Require(!arrow.HasMetadata && arrow.Name == fields[i].Name
                && arrow.IsNullable == (fields[i].RepetitionType == FieldRepetitionType.Optional),
                "Arrow field metadata/name/nullability");
            if (signatures[i] is not null)
            {
                var signature = ArrowSignature(arrow.DataType);
                Require(signature == signatures[i], "Retained Arrow semantics are not redundant with Parquet");
            }
        }

    }

    private static void ValidateSchemaTree(IReadOnlyList<SchemaElement> schema)
    {
        // Each element consumes one outstanding child slot and contributes its own children.
        long pending = 1;
        for (int i = 0; i < schema.Count; i++)
        {
            var node = schema[i];
            if (pending == 0 || node.NumChildren is < 0 || (node.Type is null && node.NumChildren is null)
                || (node.Type is not null && (i == 0 || node.NumChildren is > 0))
                || (i != 0 && node.RepetitionType is null)
                || (node.Type == PhysicalType.FixedLenByteArray && node.TypeLength is null or <= 0))
                throw ParquetPruneException.Invalid();
            pending += (long)(node.NumChildren ?? 0) - 1;
        }
        if (pending != 0) throw ParquetPruneException.Invalid();
        Require(schema.Count > 1, "empty schema");
    }

    internal static byte[] DecodeArrowValue(string? encoded, CancellationToken token = default)
    {
        if (encoded is null) throw ParquetPruneException.Invalid();
        if (encoded.Length > 1_400_000) throw ParquetPruneException.Limit();
        int chars = 0, padding = 0;
        for (int i = 0; i < encoded.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            char ch = encoded[i];
            if (ch is ' ' or '\t' or '\r' or '\n') continue;
            chars++;
            if (ch == '=') padding++;
            else if (padding != 0) throw ParquetPruneException.Invalid();
        }
        if ((chars & 3) != 0 || padding > 2) throw ParquetPruneException.Invalid();
        int decoded = chars / 4 * 3 - padding;
        if (decoded > 1_048_576) throw ParquetPruneException.Limit();
        if (decoded < 12) throw ParquetPruneException.Invalid();
        return Convert.FromBase64String(encoded);
    }

    // Resolve both generations of annotation once per leaf, before applying retention policy.
    private static LogicalType? ResolveAnnotation(SchemaElement field)
    {
        var legacy = field.ConvertedType;
        var modern = field.LogicalType;
        if (!Enum.IsDefined(field.Type!.Value)) throw Unsupported("physical type");
        LogicalType? fromLegacy = legacy switch
        {
            null => null,
            ConvertedType.Int8 => new LogicalType.IntType(8, true),
            ConvertedType.Int16 => new LogicalType.IntType(16, true),
            ConvertedType.Int32 => new LogicalType.IntType(32, true),
            ConvertedType.Int64 => new LogicalType.IntType(64, true),
            ConvertedType.Uint8 => new LogicalType.IntType(8, false),
            ConvertedType.Uint16 => new LogicalType.IntType(16, false),
            ConvertedType.Uint32 => new LogicalType.IntType(32, false),
            ConvertedType.Uint64 => new LogicalType.IntType(64, false),
            ConvertedType.Utf8 => new LogicalType.StringType(),
            ConvertedType.Date => new LogicalType.DateType(),
            ConvertedType.Decimal => new LogicalType.DecimalType(field.Scale ?? (modern as LogicalType.DecimalType)?.Scale ?? 0,
                field.Precision ?? (modern as LogicalType.DecimalType)?.Precision ?? 0),
            ConvertedType.TimeMillis or ConvertedType.TimeMicros => new LogicalType.TimeType(
                (modern as LogicalType.TimeType)?.IsAdjustedToUtc ?? true,
                legacy == ConvertedType.TimeMillis ? TimeUnit.Millis : TimeUnit.Micros),
            ConvertedType.TimestampMillis or ConvertedType.TimestampMicros => new LogicalType.TimestampType(
                (modern as LogicalType.TimestampType)?.IsAdjustedToUtc ?? true,
                legacy == ConvertedType.TimestampMillis ? TimeUnit.Millis : TimeUnit.Micros),
            _ when legacy.HasValue && Enum.IsDefined(legacy.Value) && IsProfileAnnotation(modern) => throw ParquetPruneException.Invalid(),
            _ => throw Unsupported("converted type")
        };
        if (modern != null && !IsProfileAnnotation(modern))
        {
            if (fromLegacy != null && modern is not LogicalType.UnknownLogicalType) throw ParquetPruneException.Invalid();
            throw Unsupported("logical type");
        }
        if (modern != null && fromLegacy != null && modern != fromLegacy) throw ParquetPruneException.Invalid();
        var annotation = modern ?? fromLegacy;
        if (annotation is LogicalType.DecimalType dec)
        {
            if (dec.Scale < 0 || dec.Precision <= 0 || dec.Scale > dec.Precision ||
                (field.Scale.HasValue && dec.Scale != field.Scale) || (field.Precision.HasValue && dec.Precision != field.Precision))
                throw ParquetPruneException.Invalid();
        }
        else Require(field.Scale == null && field.Precision == null, "decimal parameters");

        bool storageMatches = annotation switch
        {
            LogicalType.IntType integer => integer.BitWidth is 8 or 16 or 32 or 64 &&
                field.Type == (integer.BitWidth == 64 ? PhysicalType.Int64 : PhysicalType.Int32),
            LogicalType.StringType => field.Type == PhysicalType.ByteArray,
            LogicalType.DateType => field.Type == PhysicalType.Int32,
            LogicalType.TimeType time => field.Type == (time.Unit == TimeUnit.Millis ? PhysicalType.Int32 : PhysicalType.Int64),
            LogicalType.TimestampType => field.Type == PhysicalType.Int64,
            LogicalType.DecimalType number => field.Type switch
            {
                PhysicalType.Int32 => number.Precision <= 9,
                PhysicalType.Int64 => number.Precision <= 18,
                PhysicalType.FixedLenByteArray => number.Precision <= Math.Floor((8.0 * field.TypeLength!.Value - 1) * Math.Log10(2)),
                PhysicalType.ByteArray => true,
                _ => false
            },
            _ => true
        };
        if (!storageMatches) throw ParquetPruneException.Invalid();
        if (legacy == ConvertedType.Decimal && modern == null && field.Scale == null)
            throw Unsupported("legacy decimal requires an explicit scale");
        ValidateTypeLength(field, annotation);
        if (annotation == null && field.Type is PhysicalType.Int32 or PhysicalType.Int64)
            return new LogicalType.IntType(field.Type == PhysicalType.Int32 ? 32 : 64, true);
        return annotation;
    }

    private static void ValidateTypeLength(SchemaElement field, LogicalType? annotation)
    {
        if (field.TypeLength is not int length) return;
        if (field.Type == PhysicalType.FixedLenByteArray)
        {
            // The schema tree check already requires a positive byte count.
            Require(length <= 65536, "fixed binary length");
            return;
        }

        // On other leaves the optional length bounds bits per value. It does
        // not replace the logical type or change the physical statistics layout.
        int maxBits = field.Type switch
        {
            PhysicalType.Boolean => 1,
            PhysicalType.Int32 or PhysicalType.Int64 when annotation is LogicalType.IntType integer => integer.BitWidth,
            PhysicalType.Int32 or PhysicalType.Float => 32,
            PhysicalType.Int64 or PhysicalType.Double => 64,
            PhysicalType.Int96 => 96,
            PhysicalType.ByteArray => int.MaxValue,
            _ => throw Unsupported("physical type")
        };
        if (length <= 0 || length > maxBits) throw ParquetPruneException.Invalid();
    }

    private static bool IsProfileAnnotation(LogicalType? annotation) =>
        annotation is LogicalType.IntType or LogicalType.StringType or LogicalType.DecimalType
            or LogicalType.DateType or LogicalType.TimeType or LogicalType.TimestampType;

    private static string? ParquetSignature(SchemaElement field, LogicalType? annotation) => annotation switch
    {
        LogicalType.IntType integer => (integer.IsSigned ? "i" : "u") + integer.BitWidth,
        LogicalType.StringType => "string",
        LogicalType.DecimalType or LogicalType.DateType or LogicalType.TimeType or LogicalType.TimestampType => null,
        _ => field.Type switch
        {
            PhysicalType.Boolean => "bool",
            PhysicalType.Float => "f32",
            PhysicalType.Double => "f64",
            PhysicalType.ByteArray => "binary",
            PhysicalType.FixedLenByteArray => "fixed:" + field.TypeLength,
            PhysicalType.Int96 => null,
            _ => throw Unsupported("physical type")
        }
    };

    private static string ArrowSignature(IArrowType type) => type.TypeId switch
    {
        ArrowTypeId.Boolean => "bool",
        ArrowTypeId.Int8 => "i8",
        ArrowTypeId.Int16 => "i16",
        ArrowTypeId.Int32 => "i32",
        ArrowTypeId.Int64 => "i64",
        ArrowTypeId.UInt8 => "u8",
        ArrowTypeId.UInt16 => "u16",
        ArrowTypeId.UInt32 => "u32",
        ArrowTypeId.UInt64 => "u64",
        ArrowTypeId.Float => "f32",
        ArrowTypeId.Double => "f64",
        ArrowTypeId.String => "string",
        ArrowTypeId.Binary => "binary",
        ArrowTypeId.FixedSizedBinary when type is FixedSizeBinaryType fixedType
            => "fixed:" + fixedType.ByteWidth,
        _ => throw Unsupported("Arrow-only, nested, temporal, decimal, dictionary or unknown type: " + type.Name)
    };

    private static void Require(bool condition, string reason) { if (!condition) throw Unsupported(reason); }
    private static NotSupportedException Unsupported(string reason) => new("Outside projection profile: " + reason);
}
