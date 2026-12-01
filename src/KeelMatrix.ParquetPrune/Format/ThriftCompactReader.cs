// Copyright (c) clast-project. All rights reserved.
// Adapted by KeelMatrix for bounded, internal footer projection.
// Licensed under the Apache License, Version 2.0. See licenses/EngineeredWood/LICENSE for license information.

using System.Buffers.Binary;
using KeelMatrix.ParquetPrune;
using EngineeredWood.Encodings;

namespace EngineeredWood.Parquet.Thrift;

/// <summary>
/// Bounded Thrift Compact Protocol decoder over a <see cref="ReadOnlySpan{T}"/>.
/// </summary>
internal ref struct ThriftCompactReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;
    private readonly CancellationToken _token;
    private int _chunks;
    private short _lastFieldId;
    // Admission: fixed-depth struct identities plus aggregate allocation budget.
    private ulong _seenFields;
    private readonly ulong[] _seenStack = new ulong[8];
    private int _objects, _elements, _binaryBytes;
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    // Separate field identity contexts for each nested struct.
    private const int MaxNesting = 8;
    private readonly short[] _parents = new short[MaxNesting];
    private int _stackDepth;

    // Pending boolean value from field header (compact protocol encodes bool in type nibble).
    private bool _hasPendingBool;
    private bool _pendingBoolValue;

    public ThriftCompactReader(ReadOnlySpan<byte> data, CancellationToken token = default)
    {
        _data = data;
        _token = token;
        _position = 0;
        _lastFieldId = 0;
        _seenFields = 0; _objects = 0; _elements = 0; _binaryBytes = 0;
        _stackDepth = 0;
        _hasPendingBool = false;
        _pendingBoolValue = false;

    }

    /// <summary>Current read position within the data span.</summary>
    public int Position => _position;

    /// <summary>The bytes read since <paramref name="start"/>, an earlier <see cref="Position"/>.</summary>
    public ReadOnlySpan<byte> ReadSince(int start) => _data.Slice(start, _position - start);

    /// <summary>Bytes left to read. Every list element occupies at least one, which bounds a list's count.</summary>
    public int Remaining => _data.Length - _position;

    public byte ReadByte()
    {
        if (_position >= _data.Length)
            throw new ParquetFormatException("Unexpected end of Thrift data.");
        return _data[_position++];
    }

    /// <summary>Reads an unsigned variable-length integer (ULEB128).</summary>
    /// <remarks>
    /// Bounded here rather than through <see cref="Varint.ReadUnsigned"/>, which checks nothing: a
    /// varint whose last byte still has its continuation bit set would otherwise run off the end of
    /// the span as an <see cref="IndexOutOfRangeException"/>.
    /// </remarks>
    public ulong ReadVarint()
    {
        ulong result = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (_position >= _data.Length)
                throw new ParquetFormatException("Unexpected end of Thrift data reading a varint.");
            byte b = _data[_position++];
            // The tenth byte carries only bit 63; more would be shifted out and lost.
            if (shift == 63 && (b & 0x7E) != 0)
                throw new ParquetFormatException("Thrift varint overflows 64 bits.");
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
        }

        throw new ParquetFormatException("Thrift varint is longer than 10 bytes.");
    }

    /// <summary>Reads a varint that must fit a non-negative <see cref="int"/>: a length or a count.</summary>
    private int ReadVarintInt32()
    {
        ulong value = ReadVarint();
        if (value > int.MaxValue)
            throw new ParquetFormatException($"Thrift length or count {value} is out of range.");
        return (int)value;
    }

    /// <summary>Reads a zigzag-encoded 32-bit integer.</summary>
    public int ReadZigZagInt32()
    {
        long value = ReadZigZagInt64();
        if (value is < int.MinValue or > int.MaxValue)
            throw new ParquetFormatException($"Thrift i32 value {value} is out of range.");
        return (int)value;
    }

    /// <summary>Reads a zigzag-encoded 64-bit integer.</summary>
    public long ReadZigZagInt64() => Varint.ZigzagDecode(unchecked((long)ReadVarint()));

    /// <summary>Reads a 16-bit integer (zigzag encoded in compact protocol).</summary>
    public short ReadI16()
    {
        return checked((short)ReadZigZagInt32());
    }

    /// <summary>Reads a 64-bit IEEE double (8 bytes little-endian).</summary>
    public double ReadDouble()
    {
        if (_position + 8 > _data.Length)
            throw new ParquetFormatException("Unexpected end of Thrift data reading double.");
#if NET8_0_OR_GREATER
        double value = BinaryPrimitives.ReadDoubleLittleEndian(_data.Slice(_position));
#else
        double value = BitConverter.ToDouble(_data.Slice(_position).ToArray(), 0);
#endif
        _position += 8;
        return value;
    }

    /// <summary>Reads a binary field (length-prefixed byte sequence).</summary>
    public ReadOnlySpan<byte> ReadBinary()
    {
        int length = ReadVarintInt32();
        if (length > 2_097_152) throw ParquetPruneException.Limit();
        _binaryBytes += length;
        if (length > 2_097_152 || _binaryBytes > 8_388_608) throw ParquetPruneException.Limit();
        if (length > _data.Length - _position)
            throw new ParquetFormatException("Invalid binary length in Thrift data.");
        var span = _data.Slice(_position, length);
        _position += length;
        return span;
    }

    /// <summary>Reads a UTF-8 string field.</summary>
    public string ReadString(int maxBytes = 2_097_152)
    {
        var bytes = ReadBinary();
        if (bytes.Length > maxBytes) throw ParquetPruneException.Limit();
#if NET8_0_OR_GREATER
        return StrictUtf8.GetString(bytes);
#else
        return StrictUtf8.GetString(bytes.ToArray());
#endif
    }

    /// <summary>Reads a boolean value. If the bool was encoded in the field header, returns that cached value.</summary>
    public bool ReadBool()
    {
        if (_hasPendingBool)
        {
            _hasPendingBool = false;
            return _pendingBoolValue;
        }
        return ReadByte() == 1;
    }

    /// <summary>
    /// Reads the next field header. Returns the wire type and field ID.
    /// Returns <see cref="ThriftType.Stop"/> when the struct is complete.
    /// </summary>
    public (ThriftType Type, short FieldId) ReadFieldHeader()
    {
        byte header = ReadByte();
        if (header == 0)
            return (ThriftType.Stop, 0);

        var type = (ThriftType)(header & 0x0F);
        int delta = (header >> 4) & 0x0F;

        short fieldId;
        if (delta != 0)
        {
            // Short form: delta encoded from previous field ID.
            fieldId = checked((short)(_lastFieldId + delta));
        }
        else
        {
            // Long form: field ID follows as zigzag i16.
            fieldId = ReadI16();
        }

        if (fieldId is < 1 or > 63 || (_seenFields & (1UL << fieldId)) != 0)
            throw new ParquetFormatException("Invalid or duplicate struct field");
        _seenFields |= 1UL << fieldId;
        _lastFieldId = fieldId;

        // In compact protocol, boolean values are encoded directly in the type nibble.
        if (type == ThriftType.Stop) throw new ParquetFormatException("Invalid field header.");
        if (type == ThriftType.BooleanTrue)
        {
            _hasPendingBool = true;
            _pendingBoolValue = true;
        }
        else if (type == ThriftType.BooleanFalse)
        {
            _hasPendingBool = true;
            _pendingBoolValue = false;
        }

        return (type, fieldId);
    }

    /// <summary>Reads a list header, returning element type and count.</summary>
    public (ThriftType ElementType, int Count) ReadListHeader()
    {
        byte header = ReadByte();
        int count = (header >> 4) & 0x0F;
        ThriftType elementType;

        if (count == 15)
        {
            // Large list: count follows as varint.
            count = ReadVarintInt32();
            elementType = (ThriftType)(header & 0x0F);
        }
        else
        {
            elementType = (ThriftType)(header & 0x0F);
        }

        return (elementType, count);
    }

    /// <summary>
    /// Reads a list header whose count is about to size an allocation or a loop. Every element, a
    /// bool included, takes at least a byte, so a count larger than the bytes left cannot be real.
    /// </summary>
    public (ThriftType ElementType, int Count) ReadBoundedListHeader(int maximum = 4097)
    {
        var (elementType, count) = ReadListHeader();
        if (count > maximum) throw ParquetPruneException.Limit();
        _elements += count;
        if (count > 4097 || _elements > 262144) throw ParquetPruneException.Limit();
        if (count > Remaining)
            throw new ParquetFormatException($"Thrift list claims {count} elements in {Remaining} bytes.");
        return (elementType, count);
    }

    /// <summary>Reads a map header, returning key type, value type, and count.</summary>
    public (ThriftType KeyType, ThriftType ValueType, int Count) ReadMapHeader()
    {
        int count = ReadVarintInt32();
        if (count == 0)
            return (ThriftType.Stop, ThriftType.Stop, 0);

        byte types = ReadByte();
        var keyType = (ThriftType)((types >> 4) & 0x0F);
        var valueType = (ThriftType)(types & 0x0F);
        return (keyType, valueType, count);
    }

    /// <summary>Saves the current field ID context before descending into a nested struct.</summary>
    public void PushStruct()
    {
        _token.ThrowIfCancellationRequested();
        if (++_objects > 131072 || _stackDepth >= MaxNesting) throw ParquetPruneException.Limit();
        _seenStack[_stackDepth] = _seenFields;
        _seenFields = 0;

        _parents[_stackDepth] = _lastFieldId;
        _stackDepth++;
        _lastFieldId = 0;
    }

    /// <summary>Restores the field ID context after returning from a nested struct.</summary>
    public void PopStruct()
    {
        if (_stackDepth <= 0)
            throw new ParquetFormatException("Thrift struct stack underflow.");

        _stackDepth--;
        _seenFields = _seenStack[_stackDepth];
        _lastFieldId = _parents[_stackDepth];
    }

    public void CountChunks(int count)
    {
        _chunks += count;
        if (_chunks > 16384) throw ParquetPruneException.Limit();
    }

}
