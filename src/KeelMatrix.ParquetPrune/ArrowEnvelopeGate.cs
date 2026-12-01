using System.Buffers.Binary;
using System.Text;

namespace KeelMatrix.ParquetPrune;

/// <summary>Checks the bounded, flat subset of Arrow 23 Message.fbs and Schema.fbs before object construction.</summary>
internal readonly ref struct ArrowEnvelopeGate(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> bytes = data;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Validate(ReadOnlySpan<byte> messageBytes, int expectedFields, CancellationToken token)
    {
        var reader = new ArrowEnvelopeGate(messageBytes);
        reader.ReadSchema(expectedFields, token);
    }

    private void ReadSchema(int expectedFields, CancellationToken token)
    {
        int message = Indirect(0);
        CheckTable(message, 5);
        if (Scalar16(message, 0) is not (3 or 4) || Scalar8(message, 1) != 1 ||
            Scalar64(message, 3) != 0 || VectorCount(message, 4, 4) != 0) throw new NotSupportedException();

        int schema = Object(message, 2);
        CheckTable(schema, 4);
        if (Scalar16(schema, 0) != 0 || VectorCount(schema, 2, 4) != 0 || VectorCount(schema, 3, 8) != 0)
            throw new NotSupportedException();

        int vector = Object(schema, 1);
        int count = I32(vector);
        if (count > 1024) throw ParquetPruneException.Limit();
        if (count != expectedFields || count < 1) throw ParquetPruneException.Invalid();
        CheckRange(vector + 4, count * 4);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int field = Indirect(vector + 4 + i * 4);
            CheckTable(field, 7);
            CheckString(field, 0);
            if (Scalar8(field, 1) > 1) throw ParquetPruneException.Invalid();
            if (Field(field, 4, 4) != 0 || VectorCount(field, 5, 4) != 0 || VectorCount(field, 6, 4) != 0)
                throw new NotSupportedException();
            CheckType(Scalar8(field, 2), Object(field, 3));
        }
    }

    private void CheckType(int kind, int table)
    {
        switch (kind)
        {
            case 4: // Binary
            case 5: // Utf8
            case 6: // Bool
                CheckTable(table, 0);
                break;
            case 2: // Int
                CheckTable(table, 2);
                if (Scalar32(table, 0) is not (8 or 16 or 32 or 64) || Scalar8(table, 1) > 1)
                    throw ParquetPruneException.Invalid();
                break;
            case 3: // FloatingPoint
                CheckTable(table, 1);
                if (Scalar16(table, 0) is not (1 or 2)) throw new NotSupportedException();
                break;
            case 7: // Decimal
                CheckTable(table, 3);
                int precision = Scalar32(table, 0);
                int width = Scalar32(table, 2, 128);
                int maxPrecision = width switch { 32 => 9, 64 => 18, 128 => 38, 256 => 76, _ => 0 };
                if (precision < 1 || precision > maxPrecision) throw ParquetPruneException.Invalid();
                _ = Scalar32(table, 1);
                break;
            case 8: // Date
                CheckTable(table, 1);
                if (Scalar16(table, 0) > 1) throw ParquetPruneException.Invalid();
                break;
            case 9: // Time
                CheckTable(table, 2);
                int timeUnit = Scalar16(table, 0, 1);
                int bitWidth = Scalar32(table, 1, 32);
                if (timeUnit > 3 || bitWidth != (timeUnit < 2 ? 32 : 64)) throw ParquetPruneException.Invalid();
                break;
            case 10: // Timestamp
                CheckTable(table, 2);
                if (Scalar16(table, 0) > 3) throw ParquetPruneException.Invalid();
                if (Field(table, 1, 4) != 0) CheckString(table, 1);
                break;
            case 15: // FixedSizeBinary
                CheckTable(table, 1);
                if (Scalar32(table, 0) is < 1 or > 65536) throw new NotSupportedException();
                break;
            case 18: // Duration
                CheckTable(table, 1);
                if (Scalar16(table, 0, 1) > 3) throw ParquetPruneException.Invalid();
                break;
            default:
                throw new NotSupportedException();
        }
    }

    private void CheckTable(int table, int fields)
    {
        int vtable = checked(table - I32(table));
        int length = U16(vtable);
        int objectSize = U16(checked(vtable + 2));
        if (length < 4 || (length & 1) != 0 || objectSize < 4) throw ParquetPruneException.Invalid();
        if (length > 4 + fields * 2) throw new NotSupportedException();
        CheckRange(vtable, length);
        CheckRange(table, objectSize);
    }

    private int Field(int table, int index, int width)
    {
        int vtable = checked(table - I32(table));
        int slot = 4 + 2 * index;
        if (slot >= U16(vtable)) return 0;
        int offset = U16(vtable + slot);
        if (offset == 0) return 0;
        if (offset < 4 || offset > U16(vtable + 2) - width) throw ParquetPruneException.Invalid();
        return table + offset;
    }

    private int Object(int table, int index)
    {
        int field = Field(table, index, 4);
        if (field == 0) throw ParquetPruneException.Invalid();
        return Indirect(field);
    }

    private int VectorCount(int table, int index, int width)
    {
        int field = Field(table, index, 4);
        if (field == 0) return 0;
        int vector = Indirect(field);
        int count = I32(vector);
        if (count < 0 || count > (bytes.Length - vector - 4) / width) throw ParquetPruneException.Invalid();
        return count;
    }

    private void CheckString(int table, int index)
    {
        int vector = Object(table, index);
        int size = I32(vector);
        if (size > 4096) throw ParquetPruneException.Limit();
        if (size < 0) throw ParquetPruneException.Invalid();
        CheckRange(vector + 4, size + 1);
        if (bytes[vector + 4 + size] != 0) throw ParquetPruneException.Invalid();
        _ = Utf8.GetCharCount(bytes.Slice(vector + 4, size));
    }

    private int Scalar8(int table, int index)
    {
        int position = Field(table, index, 1);
        return position == 0 ? 0 : bytes[position];
    }

    private int Scalar16(int table, int index, int fallback = 0)
    {
        int position = Field(table, index, 2);
        return position == 0 ? fallback : U16(position);
    }

    private int Scalar32(int table, int index, int fallback = 0)
    {
        int position = Field(table, index, 4);
        return position == 0 ? fallback : I32(position);
    }

    private long Scalar64(int table, int index)
    {
        int position = Field(table, index, 8);
        return position == 0 ? 0 : BinaryPrimitives.ReadInt64LittleEndian(bytes[position..]);
    }

    private int Indirect(int position)
    {
        int distance = I32(position);
        if (distance <= 0 || distance > bytes.Length - 4 - position) throw ParquetPruneException.Invalid();
        return position + distance;
    }

    private int I32(int position)
    {
        CheckRange(position, 4);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes[position..]);
    }

    private int U16(int position)
    {
        CheckRange(position, 2);
        return BinaryPrimitives.ReadUInt16LittleEndian(bytes[position..]);
    }

    private void CheckRange(int position, int size)
    {
        if (position < 0 || position > bytes.Length - size) throw ParquetPruneException.Invalid();
    }
}
