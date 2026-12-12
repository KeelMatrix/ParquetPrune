using System.Buffers.Binary;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal static class FloatingInterval
{
    internal static void Validate(Statistics stats, int nativeBits, int? width, bool typeOrder,
        long slots, bool knownValues)
    {
        checked
        {
            int fractionBits = nativeBits == 32 ? 23 : 52;
            Int128 sign = Int128.One << (nativeBits - 1);
            Int128 fractions = Int128.One << fractionBits;
            Int128 infinity = sign - fractions;
            Int128 nanCodes = 2 * (fractions - 1);

            // Magnitude bits are consecutive from zero through infinity. Reverse
            // their order for negatives. NaN sentinels never constrain the other side.
            Int128? Coordinate(byte[]? bytes)
            {
                if (bytes == null) return null;
                Int128 bits = nativeBits == 32 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
                    : BinaryPrimitives.ReadUInt64LittleEndian(bytes);
                Int128 magnitude = bits & (sign - 1);
                if (magnitude <= infinity) return bits < sign ? magnitude : -magnitude;
                if (stats.NanCount.HasValue) throw ParquetPruneException.Invalid();
                return null;
            }

            // Decode even unordered fields to check the explicit NaN count contract.
            Int128? legacyMin = Coordinate(stats.Min), legacyMax = Coordinate(stats.Max);
            Int128? min = Coordinate(stats.MinValue), max = Coordinate(stats.MaxValue);
            if (!typeOrder) min = max = null;
            Int128 lower = Int128.Max(legacyMin ?? -infinity, min ?? -infinity);
            Int128 upper = Int128.Min(legacyMax ?? infinity, max ?? infinity);

            // An observed extremum must survive the intersection on its own side.
            bool exactMin = min.HasValue && stats.IsMinValueExact == true;
            bool exactMax = max.HasValue && stats.IsMaxValueExact == true;
            if (lower > upper || legacyMin < lower || legacyMax > upper ||
                (exactMin && min < lower) || (exactMax && max > upper))
                throw ParquetPruneException.Invalid();

            bool sawMin = legacyMin.HasValue || exactMin;
            bool sawMax = legacyMax.HasValue || exactMax;
            int observed = sawMin || sawMax ? 1 : 0;
            if (sawMin && sawMax && lower != upper) observed = 2;
            // Zero is one observation but can contribute two distinct encodings.
            Int128 capacity = upper - lower + 1 + (lower <= 0 && upper >= 0 ? 1 : 0);
            bool hasBounds = stats.Min != null || stats.Max != null || stats.MinValue != null || stats.MaxValue != null;
            Int128 ordinarySlots = stats.NanCount is long known ? (Int128)slots - known : slots;
            Int128 minimum = observed;
            if (hasBounds || (knownValues && ordinarySlots > 0)) minimum = Int128.Max(minimum, 1);
            if (minimum > ordinarySlots || minimum > capacity) throw ParquetPruneException.Invalid();

            Int128 maximum;
            if (stats.NanCount is long count)
            {
                if (count > 0) minimum++;
                maximum = Int128.Min(ordinarySlots, capacity) + Int128.Min(count, nanCodes);
            }
            else
            {
                // Missing nan_count leaves room for NaNs, even with exact extrema.
                maximum = Int128.Min(slots, capacity + nanCodes);
            }
            maximum = Int128.Min(maximum, Int128.One << (width ?? nativeBits));
            if (minimum > maximum || stats.DistinctCount < minimum || stats.DistinctCount > maximum)
                throw ParquetPruneException.Invalid();
        }
    }
}
