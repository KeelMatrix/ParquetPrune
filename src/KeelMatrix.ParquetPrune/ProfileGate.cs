using TimeUnit = EngineeredWood.Parquet.Metadata.TimeUnit;
using System.Buffers.Binary;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal static class ProfileGate
{
    internal static void Validate(FileMetaData meta, HashSet<string> keep, CancellationToken token)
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
        foreach (var field in fields)
        {
            token.ThrowIfCancellationRequested();
            if (!keep.Contains(field.Name)) ValidateDiscarded(field);
        }
        var signatures = fields.Select(f => keep.Contains(f.Name) ? ParquetSignature(f) : null).ToArray();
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
                ColumnDeclarations.Validate(column, fields[i], meta.ColumnOrders is not null);
            }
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

    private static void ValidateDiscarded(SchemaElement field)
    {
        var legacy = field.ConvertedType;
        var modern = field.LogicalType;
        if (modern is LogicalType.DecimalType || legacy == ConvertedType.Decimal)
        {
            Require(modern is null or LogicalType.DecimalType && legacy is null or ConvertedType.Decimal,
                "decimal annotations");
            var logical = modern as LogicalType.DecimalType;
            int? scale = logical?.Scale ?? field.Scale;
            int? precision = logical?.Precision ?? field.Precision;
            Require(scale >= 0 && precision > 0 && scale <= precision &&
                (field.Scale == null || field.Scale == scale) && (field.Precision == null || field.Precision == precision),
                "decimal precision or scale");
            Require(field.Type switch
            {
                PhysicalType.Int32 => precision <= 9 && field.TypeLength == null,
                PhysicalType.Int64 => precision <= 18 && field.TypeLength == null,
                PhysicalType.ByteArray => field.TypeLength == null,
                PhysicalType.FixedLenByteArray => field.TypeLength is > 0 and <= 65536 &&
                    precision <= Math.Floor((8.0 * field.TypeLength.Value - 1) * Math.Log10(2)),
                _ => false
            }, "decimal storage");
            return;
        }
        Require(field.Scale == null && field.Precision == null, "decimal parameters");
        if (modern is LogicalType.DateType || legacy == ConvertedType.Date)
        {
            Require(modern is null or LogicalType.DateType && legacy is null or ConvertedType.Date &&
                field.Type == PhysicalType.Int32 && field.TypeLength == null, "date storage");
            return;
        }
        if (modern is LogicalType.TimeType or LogicalType.TimestampType ||
            legacy is ConvertedType.TimeMillis or ConvertedType.TimeMicros or ConvertedType.TimestampMillis or ConvertedType.TimestampMicros)
        {
            bool clock = modern is LogicalType.TimeType || modern is null && legacy is ConvertedType.TimeMillis or ConvertedType.TimeMicros;
            var unit = modern switch
            {
                LogicalType.TimeType time => time.Unit,
                LogicalType.TimestampType stamp => stamp.Unit,
                null => legacy is ConvertedType.TimeMillis or ConvertedType.TimestampMillis ? TimeUnit.Millis : TimeUnit.Micros,
                _ => throw Unsupported("temporal annotation")
            };
            ConvertedType? compatible = (clock, unit) switch
            {
                (true, TimeUnit.Millis) => ConvertedType.TimeMillis,
                (true, TimeUnit.Micros) => ConvertedType.TimeMicros,
                (false, TimeUnit.Millis) => ConvertedType.TimestampMillis,
                (false, TimeUnit.Micros) => ConvertedType.TimestampMicros,
                _ => null
            };
            Require((legacy == null || legacy == compatible) && field.TypeLength == null &&
                field.Type == (clock && unit == TimeUnit.Millis ? PhysicalType.Int32 : PhysicalType.Int64), "temporal storage");
            return;
        }
        if (field.Type == PhysicalType.Int96)
        {
            Require(modern == null && legacy == null && field.TypeLength == null, "INT96 annotation");
            return;
        }
        _ = ParquetSignature(field);
    }

    private static string ParquetSignature(SchemaElement f)
    {
        Require(f.Type is not null && f.NumChildren is null or 0
            && f.RepetitionType is FieldRepetitionType.Optional or FieldRepetitionType.Required
            && f.Scale is null && f.Precision is null, "flat supported scalar required");
        if (f.Type is PhysicalType.Int32 or PhysicalType.Int64)
        {
            int width = f.Type == PhysicalType.Int32 ? 32 : 64;
            bool signed = true;
            if (f.LogicalType is LogicalType.IntType integer)
            { width = integer.BitWidth; signed = integer.IsSigned; }
            else Require(f.LogicalType is null, "unsupported integer logical annotation");
            if (f.ConvertedType is not null)
            {
                var old = f.ConvertedType switch
                {
                    ConvertedType.Int8 => (8, true),
                    ConvertedType.Int16 => (16, true),
                    ConvertedType.Int32 => (32, true),
                    ConvertedType.Int64 => (64, true),
                    ConvertedType.Uint8 => (8, false),
                    ConvertedType.Uint16 => (16, false),
                    ConvertedType.Uint32 => (32, false),
                    ConvertedType.Uint64 => (64, false),
                    _ => throw Unsupported("unsupported converted integer annotation")
                };
                Require(f.LogicalType is null || old == (width, signed), "conflicting integer annotations");
                (width, signed) = old;
            }
            Require(width is 8 or 16 or 32 or 64 && f.TypeLength is null
                && f.Type == (width == 64 ? PhysicalType.Int64 : PhysicalType.Int32), "integer physical width");
            return (signed ? "i" : "u") + width;
        }
        if (f.Type == PhysicalType.ByteArray && (f.LogicalType is LogicalType.StringType || f.ConvertedType == ConvertedType.Utf8))
        {
            Require(f.LogicalType is null or LogicalType.StringType && f.ConvertedType is null or ConvertedType.Utf8
                && f.TypeLength is null, "conflicting string annotations");
            return "string";
        }
        Require(f.LogicalType is null && f.ConvertedType is null, "unsupported logical/converted type");
        Require(f.Type == PhysicalType.FixedLenByteArray || f.TypeLength is null, "unexpected type length");
        return f.Type switch
        {
            PhysicalType.Boolean => "bool",
            PhysicalType.Float => "f32",
            PhysicalType.Double => "f64",
            PhysicalType.ByteArray => "binary",
            PhysicalType.FixedLenByteArray when f.TypeLength is > 0 and <= 65536 => "fixed:" + f.TypeLength,
            _ => throw Unsupported("unsupported physical type")
        };
    }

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
